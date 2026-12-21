using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Smartnet.Api.Auditing;
using Smartnet.Api.Auth;
using Smartnet.Api.Contracts;
using Smartnet.Api.Mailing;
using Smartnet.Domain.Reporting;
using Smartnet.Domain.Auditing;
using System.Globalization;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Identity;
using Smartnet.Domain.Ledger;
using Smartnet.Domain.Settings;
using Smartnet.Infrastructure.Persistence;
using Smartnet.Infrastructure.Reporting;

namespace Smartnet.Api.Controllers;

/// <summary>
/// Invoices — the documents engine's first writer (Phase 5, slice 1).
/// </summary>
/// <remarks>
/// One controller for what the legacy app split across four (item vs service, create vs edit): a line
/// either references an item or is free-typed, and that is the whole difference. The browser holds the
/// draft and posts it whole — the server-session cart is gone (D4). The save is one transaction behind
/// <see cref="IInvoiceCreator"/>: number, header, lines, ledger, stock and snapshot, all or none.
/// </remarks>
[ApiController]
[Route("api/invoices")]
public sealed class InvoicesController : ControllerBase
{
    private readonly IInvoiceCreator _creator;
    private readonly IInvoiceEditor _editor;
    private readonly IInvoiceDeleter _deleter;
    private readonly ICompanyContext _company;
    private readonly SmartnetDbContext _db;
    private readonly SmartnetLegacyDbContext _legacy;
    private readonly ITaxEngine _tax;
    private readonly IReceivablesLedger _ledger;
    private readonly IBusinessRuleReader _rules;
    private readonly IInvoiceRenderer _invoicePdf;
    private readonly IAuditWriter _audit;
    private readonly DocumentMailer _mailer;
    private readonly IDraftDocumentRenderer _draftPdf;
    private readonly TimeProvider _time;

    public InvoicesController(
        IInvoiceCreator creator,
        IInvoiceEditor editor,
        IInvoiceDeleter deleter,
        ICompanyContext company,
        SmartnetDbContext db,
        SmartnetLegacyDbContext legacy,
        ITaxEngine tax,
        IReceivablesLedger ledger,
        IBusinessRuleReader rules,
        IInvoiceRenderer invoicePdf,
        IAuditWriter audit,
        DocumentMailer mailer,
        IDraftDocumentRenderer draftPdf,
        TimeProvider time)
    {
        _creator = creator;
        _editor = editor;
        _deleter = deleter;
        _company = company;
        _db = db;
        _legacy = legacy;
        _tax = tax;
        _ledger = ledger;
        _rules = rules;
        _invoicePdf = invoicePdf;
        _audit = audit;
        _mailer = mailer;
        _draftPdf = draftPdf;
        _time = time;
    }

    /// <summary>
    /// An invoice that has not been raised, as a PDF marked DRAFT on every page — printed from the Drafts
    /// tab. Nothing is saved, numbered, charged or audited.
    /// </summary>
    /// <remarks>
    /// Gated by the invoice-raising permission, the one a draft itself requires: a draft carries the same
    /// commercial detail as the invoice it would become (see <c>DraftDocumentTypes</c>).
    /// </remarks>
    [HttpPost("draft-pdf")]
    [RequirePermission(Permissions.ItemInvoice)]
    public async Task<IActionResult> DraftPdf(DraftInvoicePdfRequest request, CancellationToken cancellationToken)
    {
        if (!_company.Accessible.Contains(request.CompanyId))
        {
            return NotFound();
        }

        byte[]? pdf;
        try
        {
            pdf = await _draftPdf.RenderInvoiceAsync(
                new DraftInvoicePrint(
                    request.CompanyId,
                    request.CustomerId,
                    request.Type,
                    request.Date,
                    request.PurchaseOrderNo,
                    request.ContactPerson,
                    request.DocumentDiscountPercent,
                    [.. request.Lines.Select(l => new DraftPrintLine(l.Description, l.Quantity, l.UnitPrice, l.DiscountPercent))]),
                cancellationToken).ConfigureAwait(false);
        }
        catch (TaxRateNotResolvableException notInForce)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: notInForce.Message);
        }

        return pdf is null ? NotFound() : File(pdf, "application/pdf", "draft-invoice.pdf");
    }

    /// <summary>
    /// Every invoice the caller may see, newest first — the ones this app has raised <b>and</b> the ones
    /// adopted from the legacy system.
    /// </summary>
    /// <remarks>
    /// New and legacy invoices share the one <c>invoice_h</c> table, told apart by <c>data_origin</c>. A
    /// new invoice carries typed <c>decimal</c> figures and a ledger-derived outstanding; a legacy one
    /// carries the old system's <c>varchar</c> figures, parsed defensively (a bad value is 0, never an
    /// exception — <see cref="LegacyValue"/>) and shown read-only, since there is no new-side detail view
    /// for it. The two are merged and ordered by date.
    /// </remarks>
    [HttpGet]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<ActionResult<PagedResult<InvoiceSummary>>> List(
        [FromQuery] PageRequest paging,
        [FromQuery] InvoiceListFilter filter,
        CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();
        var accessibleText = PageRequest.AsText(accessible).ToList();

        // New and legacy invoices are the SAME TABLE — invoice_h, split by data_origin — so the page
        // is taken in one ordered query over it rather than by reading both sets whole and merging in
        // memory. That is what makes paging correct here: a merge cannot be paged without reading
        // everything it merges.
        var query = _legacy.InvoiceHs.Where(h => h.Company != null && accessibleText.Contains(h.Company) && h.DeletedAt == null);

        // Customer names live in another table (and another context), so a name search resolves to
        // codes and ids first. The master is 223 rows; this is cheaper than it looks and keeps the
        // name searchable, which is how people actually look for an invoice.
        if (paging.LikePattern is { } pattern)
        {
            var matchedCodes = await _db.Customers
                .Where(c => c.Code != null && EF.Functions.Like(c.Name, pattern))
                .Select(c => c.Code!)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            query = query.Where(h =>
                EF.Functions.Like(h.Invoiceno!, pattern)
                || (h.Pono != null && EF.Functions.Like(h.Pono, pattern))
                || (h.Customer != null && matchedCodes.Contains(h.Customer)));
        }

        query = await ApplyFilterAsync(query, filter, cancellationToken).ConfigureAwait(false);

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        // indate is a varchar, but every one of the 2,485 rows is ISO yyyy-MM-dd, so ordering it as
        // text is chronological. Id is the tiebreaker, and it is not decoration: without a total
        // order, rows shift between pages and a person paging through sees some twice and misses
        // others.
        var page = await query
            .OrderByDescending(h => h.Indate)
            .ThenByDescending(h => h.Id)
            .Skip(paging.Skip)
            .Take(paging.SafePageSize)
            .Select(h => new { h.Id, h.Invoiceno, h.Indate, h.Customer, h.Invtype, h.Totamount, h.Balance, h.DataOrigin, h.Pono })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Everything below is scoped to the page — twenty-five rows, not the table.
        var newIds = page.Where(h => h.DataOrigin == "new").Select(h => h.Id).ToList();

        // Outstanding is derived from the ledger, never a stored column (B3).
        var outstanding = newIds.Count == 0
            ? new Dictionary<long, decimal>()
            : await _db.ReceivablesLedger
                .Where(e => e.InvoiceId != null && newIds.Contains(e.InvoiceId.Value))
                .GroupBy(e => e.InvoiceId!.Value)
                .Select(g => new { InvoiceId = g.Key, Balance = g.Sum(e => e.Amount) })
                .ToDictionaryAsync(x => x.InvoiceId, x => x.Balance, cancellationToken)
                .ConfigureAwait(false);

        // Which of the page's invoices have money on the suspended account — so a zero there reads
        // "Suspended", not "Paid".
        var pageIds = page.Select(h => h.Id).ToList();
        var suspended = await _db.SuspendedReceivables
            .Where(x => pageIds.Contains(x.InvoiceId) && x.Status == SuspendedReceivableStatus.Suspended)
            .GroupBy(x => x.InvoiceId)
            .Select(g => new { InvoiceId = g.Key, Amount = g.Sum(x => x.Amount) })
            .ToDictionaryAsync(x => x.InvoiceId, x => x.Amount, cancellationToken)
            .ConfigureAwait(false);

        var codes = page.Select(h => h.Customer).Where(c => c != null).Select(c => c!).Distinct().ToList();
        var namesByCode = (await _db.Customers
                .Where(c => c.Code != null && codes.Contains(c.Code))
                .Select(c => new { c.Code, c.Name })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToDictionary(c => c.Code!, c => c.Name, StringComparer.Ordinal);

        var rows = page.Select(h => new InvoiceSummary(
            h.Id,
            h.Invoiceno ?? "—",
            LegacyValue.Date(h.Indate) ?? DateOnly.MinValue,
            h.Customer is not null ? namesByCode.GetValueOrDefault(h.Customer) : null,
            h.Invtype ?? "—",
            LegacyValue.Money(h.Totamount),
            // A new invoice owns a ledger; a legacy one carries the old balance column.
            h.DataOrigin == "new"
                ? outstanding.GetValueOrDefault(h.Id)
                : LegacyValue.Money(h.Balance),
            h.DataOrigin == "new" ? "new" : "legacy",
            LegacyValue.PurchaseOrderNo(h.Pono) is { Length: > 0 } po ? po : null,
            suspended.GetValueOrDefault(h.Id))).ToList();

        return Ok(new PagedResult<InvoiceSummary>(rows, total, paging.SafePage, paging.SafePageSize));
    }

    /// <summary>
    /// Narrows the list by its column filters — all of them together, each one's values as alternatives.
    /// </summary>
    /// <remarks>
    /// Date, customer, type and origin are plain columns and filter in SQL. Status and total do not: a
    /// legacy invoice's figures are varchar, and a new invoice's outstanding lives in the ledger rather
    /// than on the row. So those two are worked out here for the rows the other filters left — the same
    /// way the list computes what it shows, so a row filtered as "Paid" is one the list shows as Paid —
    /// and the survivors' ids go back into the query, which still counts and pages in SQL.
    /// </remarks>
    private async Task<IQueryable<Infrastructure.Entities.InvoiceH>> ApplyFilterAsync(
        IQueryable<Infrastructure.Entities.InvoiceH> query,
        InvoiceListFilter filter,
        CancellationToken cancellationToken)
    {
        // indate is ISO yyyy-MM-dd text, so comparing it as text is comparing dates (see the ordering below).
        // string.Compare is translated to a SQL comparison, never run in .NET, so the culture rule is moot.
#pragma warning disable CA1309
        if (filter.DateFrom is { } from)
        {
            var fromText = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            query = query.Where(h => string.Compare(h.Indate, fromText) >= 0);
        }

        if (filter.DateTo is { } to)
        {
            var toText = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            query = query.Where(h => string.Compare(h.Indate, toText) <= 0);
        }
#pragma warning restore CA1309

        if (filter.Customer is { Length: > 0 } customerArray)
        {
            // A list, not the array: on an array C# 14 binds Contains to the span overload, which EF cannot evaluate.
            var customers = customerArray.ToList();
            query = query.Where(h => h.Customer != null && customers.Contains(h.Customer));
        }

        if (filter.Type is { Length: > 0 } typeArray)
        {
            var types = typeArray.ToList();
            query = query.Where(h => h.Invtype != null && types.Contains(h.Invtype));
        }

        if (string.Equals(filter.Origin, "new", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(h => h.DataOrigin == "new");
        }
        else if (string.Equals(filter.Origin, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(h => h.DataOrigin == null || h.DataOrigin != "new");
        }

        if (!filter.NeedsFigures)
        {
            return query;
        }

        var candidates = await query
            .Select(h => new { h.Id, h.DataOrigin, h.Totamount, h.Balance, h.Indate })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var statuses = filter.Statuses;

        // A new invoice's outstanding is its ledger sum; a legacy one carries the old balance column.
        var newIds = candidates.Where(c => c.DataOrigin == "new").Select(c => c.Id).ToList();
        var ledger = statuses.Count == 0 || newIds.Count == 0
            ? new Dictionary<long, decimal>()
            : await _db.ReceivablesLedger
                .Where(e => e.InvoiceId != null && newIds.Contains(e.InvoiceId.Value))
                .GroupBy(e => e.InvoiceId!.Value)
                .Select(g => new { InvoiceId = g.Key, Balance = g.Sum(e => e.Amount) })
                .ToDictionaryAsync(x => x.InvoiceId, x => x.Balance, cancellationToken)
                .ConfigureAwait(false);

        // Settled only because the money went to the suspended account reads Suspended, not Paid.
        var suspended = statuses.Count == 0
            ? []
            : (await _db.SuspendedReceivables
                .Where(x => x.Status == SuspendedReceivableStatus.Suspended)
                .Select(x => x.InvoiceId)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToHashSet();

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

        var matched = candidates
            .Where(c =>
            {
                var total = LegacyValue.Money(c.Totamount);
                if ((filter.MinTotal is { } min && total < min) || (filter.MaxTotal is { } max && total > max))
                {
                    return false;
                }

                if (statuses.Count == 0)
                {
                    return true;
                }

                var outstanding = c.DataOrigin == "new" ? ledger.GetValueOrDefault(c.Id) : LegacyValue.Money(c.Balance);
                var settled = outstanding <= 0m;
                var isSuspended = settled && suspended.Contains(c.Id);
                var age = LegacyValue.Date(c.Indate) is { } d ? today.DayNumber - d.DayNumber : 0;

                return (statuses.Contains("paid") && settled && !isSuspended)
                    || (statuses.Contains("suspended") && isSuspended)
                    || (statuses.Contains("unpaid") && !settled)
                    || (statuses.Contains("overdue30") && !settled && age > 30)
                    || (statuses.Contains("overdue60") && !settled && age > 60)
                    || (statuses.Contains("overdue90") && !settled && age > 90);
            })
            .Select(c => c.Id)
            .ToList();

        return query.Where(h => matched.Contains(h.Id));
    }

    /// <summary>The invoice types in use on the invoices the caller may see — the options for the Type filter.</summary>
    [HttpGet("types")]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<ActionResult<IReadOnlyList<string>>> Types(CancellationToken cancellationToken)
    {
        var accessibleText = PageRequest.AsText(_company.Accessible).ToList();

        var types = await _legacy.InvoiceHs
            .Where(h => h.Company != null && accessibleText.Contains(h.Company) && h.DeletedAt == null
                && h.Invtype != null && h.Invtype != "")
            .Select(h => h.Invtype!)
            .Distinct()
            .OrderBy(t => t)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Ok(types);
    }

    /// <summary>
    /// Every invoice line the caller may see, newest invoice first â€” the item-level view of the list.
    /// </summary>
    /// <remarks>
    /// Read off <c>invoice_l</c> joined to its header by the legacy <c>inno</c>, which this app's own lines
    /// write too, so one ordered query pages both origins. A legacy line has only varchar figures and no
    /// discount; a new line's typed figures are read afterwards for the page alone, by the shared id. The
    /// same shape as the quotation lines list.
    /// </remarks>
    /// <param name="customerId">Only this customer's invoices; omitted, every customer's.</param>
    [HttpGet("lines")]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<ActionResult<PagedResult<InvoiceLineSummary>>> Lines(
        [FromQuery] PageRequest paging,
        [FromQuery] long? customerId,
        CancellationToken cancellationToken)
    {
        var accessibleText = PageRequest.AsText(_company.Accessible).ToList();

        var query =
            from l in _legacy.InvoiceLs
            join h in _legacy.InvoiceHs on l.Inno equals h.Invoiceno
            // A voided invoice's lines are stamped too, but the header is checked as well so a voided
            // invoice never shows here whatever state its lines were left in.
            where h.Company != null && accessibleText.Contains(h.Company) && h.DeletedAt == null
            select new { Line = l, Header = h };

        if (customerId is { } id)
        {
            // invoice_h carries the customer by code â€” both origins write it â€” so the id is resolved to
            // that. An unknown id matches nothing rather than everything.
            var code = await _db.Customers
                .Where(c => c.Id == id)
                .Select(c => c.Code)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            query = query.Where(x => code != null && x.Header.Customer == code);
        }

        if (paging.LikePattern is { } pattern)
        {
            query = query.Where(x =>
                EF.Functions.Like(x.Header.Invoiceno!, pattern)
                || (x.Line.Desc != null && EF.Functions.Like(x.Line.Desc, pattern)));
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        // Header id then line id break ties, so the order is total and paging neither repeats nor skips.
        var page = await query
            .OrderByDescending(x => x.Header.Indate)
            .ThenByDescending(x => x.Header.Id)
            .ThenBy(x => x.Line.Id)
            .Skip(paging.Skip)
            .Take(paging.SafePageSize)
            .Select(x => new
            {
                x.Line.Id,
                InvoiceId = x.Header.Id,
                x.Header.Invoiceno,
                x.Header.Indate,
                x.Header.DataOrigin,
                x.Line.Desc,
                x.Line.Qty,
                x.Line.Rate,
                x.Line.Tot,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var newIds = page.Where(x => x.DataOrigin == "new").Select(x => x.Id).ToList();
        var typed = await _db.InvoiceLines
            .Where(l => newIds.Contains(l.Id))
            .Select(l => new { l.Id, l.Quantity, l.UnitPrice, l.DiscountPercent, l.Net })
            .ToDictionaryAsync(l => l.Id, cancellationToken)
            .ConfigureAwait(false);

        var rows = page.Select(x =>
        {
            var date = LegacyValue.Date(x.Indate) ?? DateOnly.MinValue;

            return typed.TryGetValue(x.Id, out var t)
                ? new InvoiceLineSummary(
                    x.Id, x.InvoiceId, x.Invoiceno ?? "â€”", date, x.Desc, t.Quantity, t.UnitPrice, t.DiscountPercent, t.Net, "new")
                : new InvoiceLineSummary(
                    x.Id, x.InvoiceId, x.Invoiceno ?? "â€”", date, x.Desc,
                    LegacyValue.Money(x.Qty), LegacyValue.Money(x.Rate), 0m, LegacyValue.Money(x.Tot), "legacy");
        }).ToList();

        return Ok(new PagedResult<InvoiceLineSummary>(rows, total, paging.SafePage, paging.SafePageSize));
    }

    /// <summary>
    /// One invoice in full — the read view. Serves both a <c>new</c> invoice (typed figures, ledger
    /// balance) and a <c>legacy</c> one adopted from the old system (its stored <c>varchar</c> figures).
    /// </summary>
    [HttpGet("{id:long}")]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<ActionResult<InvoiceDetail>> Get(long id, CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();

        var invoice = await _db.Invoices
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(
                i => i.Id == id && i.CompanyId != null && accessible.Contains(i.CompanyId.Value),
                cancellationToken)
            .ConfigureAwait(false);

        // Not one of this app's own — it may be a legacy invoice adopted into the same table.
        if (invoice is null)
        {
            return await LegacyInvoiceDetail(id, accessible, cancellationToken).ConfigureAwait(false);
        }

        var customer = await _db.Customers
            .FirstOrDefaultAsync(c => c.Id == invoice.CustomerId, cancellationToken)
            .ConfigureAwait(false);

        // The VAT flag rides along because it decides whether a PDF exists for this invoice — only the
        // non-VAT template is built.
        var company = invoice.CompanyId is { } cid
            ? await _db.Companies
                .Where(c => c.Id == cid)
                .Select(c => new { c.Name, c.IsVatRegistered })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false)
            : null;

        var companyName = company?.Name;

        var outstanding = await _db.ReceivablesLedger
            .Where(e => e.InvoiceId == id)
            .SumAsync(e => e.Amount, cancellationToken)
            .ConfigureAwait(false);

        // The detail behind that figure. Payment entries are stored negative (they reduce what is owed),
        // so the sign is flipped to read as an amount received. Ledger only — a receipt also writes a
        // legacy `payments` row, and reading both would double every payment.
        var payments = await _db.ReceivablesLedger
            .Where(e => e.InvoiceId == id && e.Type == LedgerEntryType.Payment)
            .OrderBy(e => e.OccurredAt)
            .ThenBy(e => e.Id)
            .Select(e => new InvoicePaymentLine(
                DateOnly.FromDateTime(e.OccurredAt), -e.Amount, null, e.Note))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Item vs service is the line-level distinction (slice 0-B): an invoice with any item line is an
        // item invoice, otherwise a service one.
        var kind = invoice.Lines.Any(l => l.ItemId is not null) ? "Item" : "Service";

        // The proforma this invoice was converted from, if any — the link back along the chain.
        var proforma = await _db.ProformaInvoices
            .Where(p => p.ConvertedToInvoiceId == id)
            .Select(p => new { p.Id, p.Number })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return Ok(new InvoiceDetail(
            invoice.Id,
            invoice.Number,
            invoice.Date,
            invoice.Type.ToString(),
            companyName,
            kind,
            customer?.Name,
            customer?.Code,
            invoice.PurchaseOrderNo,
            invoice.ContactPerson,
            invoice.Subtotal,
            invoice.DiscountAmount,
            invoice.DiscountPercent,
            invoice.NetTotal,
            invoice.TaxRatePercentage,
            invoice.TaxAmount,
            invoice.Total,
            invoice.Cost,
            outstanding,
            invoice.RowVersion,
            "new",
            [.. invoice.Lines.Select(l => new InvoiceLineDetail(
                l.Id, l.ItemId, l.ItemCode, l.Description, l.Quantity, l.UnitPrice, l.DiscountPercent, l.Gross, l.Net, l.Cost))],
            payments,
            proforma?.Id,
            proforma?.Number,
            await SuspensionOfAsync(invoice.Id, cancellationToken).ConfigureAwait(false),
            invoice.CustomerId,
            invoice.CompanyId));
    }

    /// <summary>The invoice's live suspension, if it has money on the suspended account.</summary>
    private Task<InvoiceSuspension?> SuspensionOfAsync(long invoiceId, CancellationToken cancellationToken) =>
        _db.SuspendedReceivables
            .Where(s => s.InvoiceId == invoiceId && s.Status == SuspendedReceivableStatus.Suspended)
            .Select(s => new InvoiceSuspension(s.Id, s.Amount, s.SuspendedOn, s.Reason, s.RowVersion))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The read view for a legacy invoice — the same shape, built from the old system's <c>varchar</c>
    /// columns, parsed defensively (a bad value is 0, never an exception — <see cref="LegacyValue"/>). Its
    /// figures are reconstructed as they were stored: the discount is subtotal less the after-discount
    /// net, the tax is total less net. Lines come from <c>invoice_l</c> by the legacy number; a legacy
    /// line carries no per-line discount or item reference, so those are 0/absent.
    /// </summary>
    private async Task<ActionResult<InvoiceDetail>> LegacyInvoiceDetail(
        long id,
        List<long> accessible,
        CancellationToken cancellationToken)
    {
        var accessibleText = accessible.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToHashSet();

        var h = await _legacy.InvoiceHs
            .FirstOrDefaultAsync(x => x.Id == id && x.DataOrigin != "new", cancellationToken)
            .ConfigureAwait(false);

        if (h is null || h.Company is null || !accessibleText.Contains(h.Company))
        {
            return NotFound();
        }

        var lines = await _legacy.InvoiceLs
            .Where(l => l.Inno == h.Invoiceno)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Resolve the line item codes to ids, so a legacy invoice edited in the new app keeps its item
        // linkage (the edit sends these ids back, and the adoption/reconcile keep the stock link).
        var lineCodes = lines.Select(l => l.Itemcode).Where(c => c != null).Distinct().ToList();
        var itemIdsByCode = (await _db.Items
            .Where(i => i.Code != null && lineCodes.Contains(i.Code))
            .Select(i => new { i.Id, i.Code })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(i => i.Code!, i => i.Id, StringComparer.Ordinal);
        long? ItemIdFor(string? code) => code is not null && itemIdsByCode.TryGetValue(code, out var iid) ? iid : null;

        var customer = h.Customer is null
            ? null
            : await _db.Customers.FirstOrDefaultAsync(c => c.Code == h.Customer, cancellationToken).ConfigureAwait(false);

        // The legacy company column is the id as a string; resolve its profile from the adopted companies.
        // The VAT flag rides along because it decides whether a PDF exists for this invoice.
        var company = long.TryParse(h.Company, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyCompanyId)
            ? await _db.Companies
                .Where(c => c.Id == legacyCompanyId)
                .Select(c => new { c.Name, c.IsVatRegistered })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false)
            : null;

        var companyName = company?.Name;

        var subtotal = LegacyValue.Money(h.Beforedisctot);
        var net = LegacyValue.Money(h.Novattotal);
        var total = LegacyValue.Money(h.Totamount);

        // Payments from the legacy table, keyed by the document number as the old app keyed them. This is
        // the complete list even now: a new receipt taken against a legacy invoice dual-writes a row here
        // as well as posting to the ledger, so reading both sources would show it twice. Amounts are
        // varchar and parsed defensively — unlike the supplier side, the customer table does record one.
        var payments = h.Invoiceno is null
            ? []
            : (await _legacy.Payments
                .Where(p => p.Invoiceno == h.Invoiceno)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
                .Select(p => new InvoicePaymentLine(
                    LegacyValue.Date(p.Paymentrecdate) ?? DateOnly.MinValue,
                    LegacyValue.Money(p.Amount),
                    p.Paym,
                    p.Payref))
                .OrderBy(p => p.Date)
                .ToList();

        // The legacy `it` column already records ITEM vs SERVICE.
        var kind = string.Equals(h.It, "ITEM", StringComparison.OrdinalIgnoreCase) ? "Item" : "Service";

        return Ok(new InvoiceDetail(
            h.Id,
            h.Invoiceno ?? "—",
            LegacyValue.Date(h.Indate) ?? DateOnly.MinValue,
            h.Invtype ?? "—",
            companyName,
            kind,
            customer?.Name ?? h.Customer,
            customer?.Code ?? h.Customer,
            h.Pono,
            h.Contactperson,
            subtotal,
            subtotal - net, // discount = pre-discount subtotal less the after-discount net
            LegacyValue.Money(h.Discountper), // the document discount rate, as stored
            net,
            LegacyValue.Money(h.Vper),
            total - net, // tax = grand total less the pre-VAT net
            total,
            LegacyValue.Money(h.Cost), // the stored document cost (item = summed, service = entered)
            LegacyValue.Money(h.Balance),
            h.RowVersion, // the legacy row's version, so an edit adopts it under a real concurrency guard
            "legacy",
            [.. lines.Select(l => new InvoiceLineDetail(
                l.Id,
                ItemIdFor(l.Itemcode),
                l.Itemcode,
                l.Desc,
                LegacyValue.Money(l.Qty),
                LegacyValue.Money(l.Rate),
                0m,
                LegacyValue.Money(l.Tot),
                LegacyValue.Money(l.Tot),
                null))],
            payments,
            Suspension: await SuspensionOfAsync(h.Id, cancellationToken).ConfigureAwait(false),
            CustomerId: customer?.Id,
            CompanyId: company is null ? null : legacyCompanyId));
    }

    /// <summary>
    /// The VAT rate a new invoice would carry for a company on a date — one rate per document.
    /// </summary>
    /// <remarks>
    /// The New Invoice screen holds the draft and posts it whole, so it never round-trips a line while the
    /// user types; but to show the VAT rate and value as they build the document, it needs the rate once.
    /// Resolved by the one tax engine (with no lines — only the rate is wanted), so the preview matches the
    /// figure <see cref="Create"/> will charge. Gated by <see cref="Permissions.ItemInvoice"/>: the person
    /// raising the invoice, not a settings administrator.
    /// </remarks>
    [HttpGet("tax-rate")]
    [RequirePermission(Permissions.ItemInvoice)]
    public async Task<ActionResult<InvoiceTaxRate>> TaxRate(
        long companyId,
        DateOnly date,
        CancellationToken cancellationToken)
    {
        if (!_company.Accessible.Contains(companyId))
        {
            return Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "You cannot raise an invoice in that company.");
        }

        var company = await _db.Companies
            .FirstOrDefaultAsync(c => c.Id == companyId, cancellationToken)
            .ConfigureAwait(false);
        if (company is null)
        {
            return NotFound();
        }

        var rates = await _db.TaxRates
            .Where(r => r.CompanyId == companyId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var calc = _tax.Calculate(new TaxCalculationRequest(
                date, company.IsVatRegistered, TaxRounding.PerLine, [], rates));

            return Ok(new InvoiceTaxRate(calc.TaxRateId, calc.TaxRateName, calc.TaxRatePercentage));
        }
        catch (TaxRateNotResolvableException notInForce)
        {
            // A VAT-registered company with no rate configured for that date is a misconfiguration the
            // caller can act on (set a rate, or check the date), and it is the same reason the save would
            // fail — surfaced here so the screen warns before they type a whole document.
            return Problem(statusCode: StatusCodes.Status409Conflict, title: notInForce.Message);
        }
    }

    /// <summary>
    /// A customer's credit standing — for the New Invoice screen's advisory when a customer is picked.
    /// </summary>
    /// <remarks>
    /// The <b>same</b> derived-ledger balance and enforcement setting the server-side gate uses (so the
    /// warning and the gate agree), surfaced so the screen can show the outstanding and the remaining
    /// headroom up front and confirm before a save that would breach it — rather than the breach only
    /// surfacing as a 409 after the whole document is typed.
    /// </remarks>
    [HttpGet("credit-status")]
    [RequirePermission(Permissions.ItemInvoice)]
    public async Task<ActionResult<CreditStatus>> CustomerCreditStatus(
        long customerId,
        long companyId,
        CancellationToken cancellationToken)
    {
        if (!_company.Accessible.Contains(companyId))
        {
            return Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "You cannot raise an invoice in that company.");
        }

        var customer = await _db.Customers
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken)
            .ConfigureAwait(false);
        if (customer is null)
        {
            return NotFound();
        }

        var outstanding = await _ledger.BalanceForCustomerAsync(customerId, cancellationToken).ConfigureAwait(false);
        var enforced = BusinessRules.AsBool(
            await _rules.ResolveAsync(companyId, BusinessRules.CreditLimitEnforced, cancellationToken).ConfigureAwait(false));

        return Ok(new CreditStatus(customer.CreditLimit, outstanding, enforced));
    }

    /// <remarks>
    /// Creating is not a reason-gated action (AUDIT.md §5 — "the record is the reason"), so no
    /// <c>X-Change-Reason</c> here; editing an issued invoice, in slice 5, is.
    /// </remarks>
    [HttpPost]
    [RequirePermission(Permissions.ItemInvoice)]
    public async Task<ActionResult<InvoiceCreatedResponse>> Create(
        CreateInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        // Deny by default extends to the company: a caller may only raise a document in a company their
        // token grants, never one they named in the body but cannot see.
        if (!_company.Accessible.Contains(request.CompanyId))
        {
            return Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "You cannot raise an invoice in that company.");
        }

        var type = request.Type == "Cash" ? InvoiceType.Cash : InvoiceType.Credit;

        InvoiceCreated created;
        try
        {
            created = await _creator.CreateAsync(
                new NewInvoice(
                    request.CompanyId,
                    request.CustomerId,
                    type,
                    request.Date,
                    request.PurchaseOrderNo,
                    request.ContactPerson,
                    [.. request.Lines.Select(l => new NewInvoiceLine(
                        l.ItemId, l.ItemCode, l.Description, l.Quantity, l.UnitPrice, l.DiscountPercent, l.Cost))],
                    request.DocumentDiscountPercent,
                    request.AcknowledgeCreditLimit,
                    request.DocumentCost),
                cancellationToken).ConfigureAwait(false);
        }
        catch (CreditLimitExceededException over)
        {
            // A soft gate, not a dead-end: the screen catches this, shows the numbers, and re-posts with
            // AcknowledgeCreditLimit once the user confirms. The code lets it tell this 409 from any other.
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = over.Message };
            problem.Extensions["code"] = "credit_limit_exceeded";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }

        return Ok(new InvoiceCreatedResponse(created.Id, created.Number, created.Total, created.Outstanding));
    }

    /// <summary>
    /// Edit an issued invoice — versioned, reason-gated, concurrency-guarded (Phase 5, slice 5).
    /// </summary>
    /// <remarks>
    /// A reason is mandatory (<see cref="RequireChangeReasonAttribute"/>, AUDIT.md §5) — editing money is
    /// exactly the change the audit trail exists to explain. A legacy row is adopted into the new model on
    /// save (see <see cref="IInvoiceEditor"/>), then edited like any other. A stale <c>ExpectedRowVersion</c>
    /// — someone else edited it since the screen loaded — is a 409, not a silent overwrite (the legacy
    /// last-write-wins bug).
    /// </remarks>
    [HttpPut("{id:long}")]
    [RequirePermission(Permissions.ItemInvoice)]
    [RequireChangeReason]
    public async Task<ActionResult<InvoiceEditedResponse>> Edit(
        long id,
        EditInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        // The invoice must exist and be in a company the caller may act in. IgnoreQueryFilters so a legacy
        // row is found too — the editor adopts it into the new model on save; without this the filtered set
        // returns nothing and a legacy invoice 404s before adoption can ever run.
        var companyId = await _db.Invoices
            .IgnoreQueryFilters()
            .Where(i => i.Id == id && i.DeletedAt == null)
            .Select(i => i.CompanyId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (companyId is null || !_company.Accessible.Contains(companyId.Value))
        {
            return NotFound();
        }

        InvoiceEdited edited;
        try
        {
            edited = await _editor.EditAsync(
                id,
                new EditInvoice(
                    request.ExpectedRowVersion,
                    request.PurchaseOrderNo,
                    request.ContactPerson,
                    request.DocumentDiscountPercent,
                    [.. request.Lines.Select(l => new EditInvoiceLine(
                        l.Id, l.ItemId, l.ItemCode, l.Description, l.Quantity, l.UnitPrice, l.DiscountPercent, l.Cost))],
                    request.DocumentCost,
                    request.Date),
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The invoice moved under the editor since the screen loaded it. Tell them to reload rather than
            // clobber the other change.
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This invoice was changed by someone else while you were editing it. Reload and try again.");
        }
        catch (InvoiceHasPaymentsException paid)
        {
            // A paid invoice cannot be edited — the payment must be deleted first (a Phase 7 action). A code
            // lets the screen tell this refusal from a concurrency conflict.
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = paid.Message };
            problem.Extensions["code"] = "invoice_has_payments";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }
        catch (InvoiceHasCreditNotesException credited)
        {
            // The linking document is removed first — void the credit note, then edit the invoice.
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = credited.Message };
            problem.Extensions["code"] = "invoice_has_credit_notes";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }
        catch (InvoiceIsSuspendedException suspended)
        {
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = suspended.Message };
            problem.Extensions["code"] = "invoice_is_suspended";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }

        return Ok(new InvoiceEditedResponse(edited.Id, edited.Number, edited.Total, edited.Outstanding, edited.VersionNo));
    }

    /// <summary>
    /// Void an issued invoice — soft, recoverable, attributable (Phase 5, slice 5).
    /// </summary>
    /// <remarks>
    /// Reason-gated (AUDIT.md §5) and <c>row_version</c>-guarded. Nothing is hard-deleted: the invoice and
    /// its lines are soft-deleted, its ledger and stock effects reversed through <b>new</b> entries. The
    /// broken legacy <c>delCN</c> is not ported — this is its correct replacement.
    /// </remarks>
    [HttpDelete("{id:long}")]
    [RequirePermission(Permissions.ItemInvoice)]
    [RequireChangeReason]
    public async Task<ActionResult<InvoiceDeleted>> Delete(
        long id,
        [FromQuery] int expectedRowVersion,
        CancellationToken cancellationToken)
    {
        // IgnoreQueryFilters so a legacy row is found too — the deleter adopts it before voiding (see
        // InvoiceDeleter); the filtered set would return nothing and 404 a legacy invoice before then.
        var companyId = await _db.Invoices
            .IgnoreQueryFilters()
            .Where(i => i.Id == id && i.DeletedAt == null)
            .Select(i => i.CompanyId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (companyId is null || !_company.Accessible.Contains(companyId.Value))
        {
            return NotFound();
        }

        try
        {
            var deleted = await _deleter.DeleteAsync(id, expectedRowVersion, cancellationToken).ConfigureAwait(false);
            return Ok(deleted);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This invoice was changed by someone else. Reload and try again.");
        }
        catch (InvoiceHasPaymentsException paid)
        {
            // Settled invoices are not voided underneath the payment — the receipt is voided first.
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = paid.Message };
            problem.Extensions["code"] = "invoice_has_payments";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }
        catch (InvoiceHasCreditNotesException credited)
        {
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = credited.Message };
            problem.Extensions["code"] = "invoice_has_credit_notes";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }
        catch (InvoiceIsSuspendedException suspended)
        {
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = suspended.Message };
            problem.Extensions["code"] = "invoice_is_suspended";
            return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
        }
    }

    /// <summary>
    /// The deleted-invoice register — the new-side replacement for the legacy DeletedInvoicesController.
    /// </summary>
    /// <remarks>
    /// Two sources, merged and newest-deletion-first (as the legacy screen ordered by <c>deldate</c>):
    /// <list type="bullet">
    /// <item><b>New-app voids</b> — invoices this app soft-deleted (slice 5). Who voided each, when, and
    /// the reason from the audit trail; every one can be restored from its History tab.</item>
    /// <item><b>Legacy deletions</b> — the historical <c>del_invoice_h</c> register the legacy app moved
    /// deleted invoices into (its <c>DeletedInvoicesController</c> read exactly this table). Shown
    /// read-only, since the new app never wrote them and they carry no surrogate key. Without these the
    /// register looks empty on a database whose only deletions predate the new app.</item>
    /// </list>
    /// Gated by <see cref="Permissions.DeletedInvoices"/> — seeing voided documents is its own right, as
    /// it was in the legacy app.
    /// </remarks>
    [HttpGet("deleted")]
    [RequirePermission(Permissions.DeletedInvoices)]
    public async Task<ActionResult<IReadOnlyList<DeletedInvoiceSummary>>> Deleted(CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();

        // --- New-app voids (soft-deleted) -----------------------------------------------------------
        // IgnoreQueryFilters drops the "not deleted" clause too, so re-assert data_origin and pick the
        // soft-deleted ones.
        var deleted = await _db.Invoices
            .IgnoreQueryFilters()
            .Where(i => i.DataOrigin == "new" && i.DeletedAt != null
                && i.CompanyId != null && accessible.Contains(i.CompanyId.Value))
            .Select(i => new { i.Id, i.Number, i.Date, i.CustomerId, i.Total, i.DeletedAt, i.DeletedBy })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var customerIds = deleted.Select(d => d.CustomerId).Distinct().ToList();
        var customerNames = await _db.Customers
            .Where(c => customerIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken)
            .ConfigureAwait(false);

        var userIds = deleted.Where(d => d.DeletedBy != null).Select(d => d.DeletedBy!.Value).Distinct().ToList();
        var userNames = await _db.Users
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Name ?? u.Username, cancellationToken)
            .ConfigureAwait(false);

        // The reason lives on the audit row the soft delete wrote — the latest Delete on each invoice.
        var ids = deleted.Select(d => d.Id.ToString(CultureInfo.InvariantCulture)).ToList();
        var reasons = (await _db.AuditLog
            .Where(a => a.EntityType == "Invoice" && a.Action == AuditAction.Delete && ids.Contains(a.EntityId))
            .OrderByDescending(a => a.ChangedAt)
            .Select(a => new { a.EntityId, a.Reason })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .GroupBy(a => a.EntityId)
            .ToDictionary(g => g.Key, g => g.First().Reason);

        var rows = deleted
            .Select(d => new DeletedInvoiceSummary(
                d.Id,
                d.Number,
                d.Date,
                customerNames.GetValueOrDefault(d.CustomerId),
                d.Total,
                d.DeletedAt!.Value,
                d.DeletedBy is { } uid ? userNames.GetValueOrDefault(uid) : null,
                reasons.GetValueOrDefault(d.Id.ToString(CultureInfo.InvariantCulture))))
            .ToList();

        // --- Legacy deletions (del_invoice_h) -------------------------------------------------------
        // The historical register the legacy app kept — every invoice its DeletedInvoicesController ever
        // listed lives here, and none of it is in invoice_h. The legacy `company` column holds the id as a
        // varchar (copied verbatim from invoice_h at delete), so it is matched against the accessible ids
        // as strings — exactly as the invoice List does for adopted legacy rows.
        var accessibleText = accessible.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();

        var legacyDeleted = await _legacy.DelInvoiceHs
            .Select(d => new
            {
                d.Invoiceno, d.Indate, d.Customer, d.Totamount, d.Company, d.Deldate, d.Deluser, d.Delreason,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        legacyDeleted = legacyDeleted.Where(d => d.Company != null && accessibleText.Contains(d.Company)).ToList();

        // Resolve customer names by code from the adopted customer master, in one pass (the legacy row
        // stores the customer code, as the old INNER JOIN cus_m ON customer = cuscode did).
        var legacyCodes = legacyDeleted.Select(d => d.Customer).Where(c => c != null).Distinct().ToList();
        var namesByCode = (await _db.Customers
            .Where(c => c.Code != null && legacyCodes.Contains(c.Code))
            .Select(c => new { c.Code, c.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(c => c.Code!, c => c.Name);

        rows.AddRange(legacyDeleted.Select(d => new DeletedInvoiceSummary(
            0, // del_invoice_h is keyless — these are history, with no new-side detail view to link to.
            d.Invoiceno ?? "—",
            LegacyValue.Date(d.Indate) ?? DateOnly.MinValue,
            d.Customer is not null ? namesByCode.GetValueOrDefault(d.Customer) : null,
            LegacyValue.Money(d.Totamount),
            ParseLegacyTimestamp(d.Deldate),
            string.IsNullOrWhiteSpace(d.Deluser) ? null : d.Deluser,
            string.IsNullOrWhiteSpace(d.Delreason) ? null : d.Delreason)));

        return Ok(rows.OrderByDescending(r => r.DeletedAt).ToList());
    }

    /// <summary>
    /// One deleted invoice in full — the detail behind a register row, keyed by document number. Resolves a
    /// <c>legacy</c> deletion (<c>del_invoice_h</c>/<c>del_invoice_l</c>) or a <c>new</c>-app void (the
    /// soft-deleted invoice), and carries <b>who deleted it, when and why for both</b> — a legacy deletion's
    /// <c>deluser</c>/<c>deldate</c>/<c>delreason</c> as much as a new void's audit trail.
    /// </summary>
    [HttpGet("deleted/{number}")]
    [RequirePermission(Permissions.DeletedInvoices)]
    public async Task<ActionResult<DeletedInvoiceDetail>> DeletedDetail(string number, CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();
        var accessibleText = accessible.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();

        // --- Legacy deletion (del_invoice_h) — the register the old app kept. If a number was ever deleted
        // more than once, the most recent deletion is the one shown. ---
        var legacyHeaders = await _legacy.DelInvoiceHs
            .Where(d => d.Invoiceno == number)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var h = legacyHeaders
            .Where(d => d.Company != null && accessibleText.Contains(d.Company))
            .OrderByDescending(d => ParseLegacyTimestamp(d.Deldate))
            .FirstOrDefault();

        if (h is not null)
        {
            var lines = await _legacy.DelInvoiceLs
                .Where(l => l.Inno == number)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var lineCodes = lines.Select(l => l.Itemcode).Where(c => c != null).Distinct().ToList();
            var itemIdsByCode = (await _db.Items
                .Where(i => i.Code != null && lineCodes.Contains(i.Code))
                .Select(i => new { i.Id, i.Code })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
                .ToDictionary(i => i.Code!, i => i.Id, StringComparer.Ordinal);
            long? ItemIdFor(string? code) => code is not null && itemIdsByCode.TryGetValue(code, out var iid) ? iid : null;

            var customer = h.Customer is null
                ? null
                : await _db.Customers.FirstOrDefaultAsync(c => c.Code == h.Customer, cancellationToken).ConfigureAwait(false);

            var companyName = long.TryParse(h.Company, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cid)
                ? await _db.Companies.Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                : null;

            var subtotal = LegacyValue.Money(h.Beforedisctot);
            var net = LegacyValue.Money(h.Novattotal);
            var total = LegacyValue.Money(h.Totamount);
            var kind = string.Equals(h.It, "ITEM", StringComparison.OrdinalIgnoreCase) ? "Item" : "Service";

            return Ok(new DeletedInvoiceDetail(
                h.Invoiceno ?? number,
                LegacyValue.Date(h.Indate) ?? DateOnly.MinValue,
                h.Invtype ?? "—",
                companyName,
                kind,
                customer?.Name,
                h.Customer,
                h.Pono,
                h.Contactperson,
                subtotal,
                subtotal - net,
                LegacyValue.Money(h.Discountper),
                net,
                LegacyValue.Money(h.Vper),
                total - net,
                total,
                "legacy",
                ParseLegacyTimestamp(h.Deldate),
                string.IsNullOrWhiteSpace(h.Deluser) ? null : h.Deluser,
                string.IsNullOrWhiteSpace(h.Delreason) ? null : h.Delreason,
                [.. lines.Select(l => new InvoiceLineDetail(
                    null,
                    ItemIdFor(l.Itemcode),
                    l.Itemcode,
                    l.Desc,
                    LegacyValue.Money(l.Qty),
                    LegacyValue.Money(l.Rate),
                    0m,
                    LegacyValue.Money(l.Tot),
                    LegacyValue.Money(l.Tot),
                    null))]));
        }

        // --- New-app void (a soft-deleted invoice this app raised) ---------------------------------
        var invoice = await _db.Invoices
            .IgnoreQueryFilters()
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(
                i => i.Number == number && i.DataOrigin == "new" && i.DeletedAt != null
                    && i.CompanyId != null && accessible.Contains(i.CompanyId.Value),
                cancellationToken)
            .ConfigureAwait(false);

        if (invoice is null)
        {
            return NotFound();
        }

        var newCustomer = await _db.Customers
            .FirstOrDefaultAsync(c => c.Id == invoice.CustomerId, cancellationToken)
            .ConfigureAwait(false);

        var newCompanyName = invoice.CompanyId is { } newCid
            ? await _db.Companies.Where(c => c.Id == newCid).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var deletedByName = invoice.DeletedBy is { } uid
            ? await _db.Users.Where(u => u.Id == uid).Select(u => u.Name ?? u.Username).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var invoiceKey = invoice.Id.ToString(CultureInfo.InvariantCulture);
        var newReason = await _db.AuditLog
            .Where(a => a.EntityType == "Invoice" && a.Action == AuditAction.Delete && a.EntityId == invoiceKey)
            .OrderByDescending(a => a.ChangedAt)
            .Select(a => a.Reason)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        // Show the lines as they stood at void; if the header and lines were soft-deleted together, fall
        // back to all of them rather than an empty list. (This query uses IgnoreQueryFilters to reach the
        // soft-deleted header, which drops the line filter too — hence the explicit clause.)
        var voidLines = invoice.Lines.Where(l => l.DeletedAt == null).ToList();
        if (voidLines.Count == 0)
        {
            voidLines = invoice.Lines.ToList();
        }

        // From the same lines the view shows, so a void whose editor had removed lines is not called an
        // item invoice on the strength of a line that was gone before it was voided.
        var newKind = voidLines.Any(l => l.ItemId is not null) ? "Item" : "Service";

        return Ok(new DeletedInvoiceDetail(
            invoice.Number,
            invoice.Date,
            invoice.Type.ToString(),
            newCompanyName,
            newKind,
            newCustomer?.Name,
            newCustomer?.Code,
            invoice.PurchaseOrderNo,
            invoice.ContactPerson,
            invoice.Subtotal,
            invoice.DiscountAmount,
            invoice.DiscountPercent,
            invoice.NetTotal,
            invoice.TaxRatePercentage,
            invoice.TaxAmount,
            invoice.Total,
            "new",
            invoice.DeletedAt!.Value,
            deletedByName,
            newReason,
            [.. voidLines.Select(l => new InvoiceLineDetail(
                l.Id, l.ItemId, l.ItemCode, l.Description, l.Quantity, l.UnitPrice, l.DiscountPercent, l.Gross, l.Net, l.Cost))]));
    }

    /// <summary>
    /// Parses a legacy <c>deldate</c> — written by the old app as <c>yyyy-MM-dd HH:mm:ss</c>
    /// (SearchInvoiceController) — defensively. A blank or unreadable value sorts last as
    /// <see cref="DateTime.MinValue"/> rather than throwing, the same posture as <see cref="LegacyValue"/>.
    /// </summary>
    private static DateTime ParseLegacyTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DateTime.MinValue;
        }

        var text = raw.Trim();
        return DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss",
                   CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact)
            ? exact
            : DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var loose)
                ? loose
                : DateTime.MinValue;
    }

    // --- Print and email (Phase 8) -----------------------------------------------------------

    /// <summary>This invoice as a printable PDF, in its company's own profile.</summary>
    /// <remarks>
    /// Serves a legacy invoice as readily as an adopted one — the renderer reads the legacy columns,
    /// which are populated either way, so printing never waits on adoption.
    ///
    /// <para>Returns 404 for a VAT-registered company: only the non-VAT invoice is built, and the
    /// renderer refuses rather than printing a tax invoice with no VAT on it.</para>
    /// </remarks>
    [HttpGet("{id:long}/pdf")]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<IActionResult> Pdf(long id, CancellationToken cancellationToken)
    {
        if (await VisibleInvoiceAsync(id, cancellationToken).ConfigureAwait(false) is not { } invoice)
        {
            return NotFound();
        }

        var pdf = await _invoicePdf.RenderAsync(id, cancellationToken).ConfigureAwait(false);

        if (pdf is null)
        {
            return NotFound();
        }

        await _audit.RecordAsync(
            AuditAction.Print,
            "Invoice",
            id.ToString(CultureInfo.InvariantCulture),
            details: new { invoiceNo = invoice.Number, document = "invoice" },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return File(pdf, "application/pdf", $"invoice-{invoice.Number}.pdf");
    }

    /// <summary>Who this invoice can be emailed to, and the message that would go with it.</summary>
    [HttpGet("{id:long}/recipients")]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<ActionResult<InvoiceRecipients>> Recipients(long id, CancellationToken cancellationToken)
    {
        if (await VisibleInvoiceAsync(id, cancellationToken).ConfigureAwait(false) is not { } invoice)
        {
            return NotFound();
        }

        var contacts = await _mailer.ContactsByCodeAsync(invoice.CustomerCode, cancellationToken).ConfigureAwait(false);
        var companyName = await InvoiceCompanyNameAsync(invoice.CompanyId, cancellationToken).ConfigureAwait(false);
        var (subject, body) = InvoiceMessage(invoice.Number, companyName);

        return Ok(new InvoiceRecipients(
            contacts,
            subject,
            body,
            $"invoice-{invoice.Number}.pdf",
            await _mailer.BlockedReasonAsync(invoice.CompanyId, contacts.Count, cancellationToken).ConfigureAwait(false)));
    }

    /// <summary>Emails the invoice, as a PDF attachment, to the chosen saved contacts.</summary>
    [HttpPost("{id:long}/email")]
    [RequirePermission(Permissions.SearchInvoice)]
    public async Task<ActionResult<EmailDocumentResponse>> Email(
        long id,
        EmailDocumentRequest request,
        CancellationToken cancellationToken)
    {
        if (await VisibleInvoiceAsync(id, cancellationToken).ConfigureAwait(false) is not { } invoice)
        {
            return NotFound();
        }

        // Re-resolved against this customer's own contacts: otherwise a posted id could send this
        // invoice to anybody's contact.
        var offered = await _mailer.ContactsByCodeAsync(invoice.CustomerCode, cancellationToken).ConfigureAwait(false);
        var chosen = offered.Where(c => request.ContactIds.Contains(c.Id)).ToList();

        if (chosen.Count == 0)
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "None of the chosen contacts belong to this invoice's customer.",
            });
        }

        var pdf = await _invoicePdf.RenderAsync(id, cancellationToken).ConfigureAwait(false);

        if (pdf is null)
        {
            return NotFound();
        }

        var companyName = await InvoiceCompanyNameAsync(invoice.CompanyId, cancellationToken).ConfigureAwait(false);
        var (subject, body) = InvoiceMessage(invoice.Number, companyName);
        var recipients = chosen.Select(c => c.Email).ToList();

        var result = await _mailer.SendAsync(
            invoice.CompanyId,
            recipients,
            subject,
            body,
            [new MailAttachment($"invoice-{invoice.Number}.pdf", "application/pdf", pdf)],
            cancellationToken).ConfigureAwait(false);

        // Recorded either way — a refusal is exactly the event someone looks for when the customer says
        // the invoice never arrived.
        await _audit.RecordAsync(
            AuditAction.Email,
            "Invoice",
            id.ToString(CultureInfo.InvariantCulture),
            details: new
            {
                invoiceNo = invoice.Number,
                document = "invoice",
                to = recipients,
                sent = result.Sent,
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return Ok(new EmailDocumentResponse(result.Sent, recipients, result.Error));
    }

    /// <summary>
    /// The invoice the caller may see, or null — its company, number and customer code.
    /// </summary>
    /// <remarks>
    /// Read off the legacy columns: <c>invoice_h</c> holds this app's invoices and the legacy ones in the
    /// same table, and an unadopted row has nothing in the typed ones.
    /// </remarks>
    private async Task<VisibleInvoice?> VisibleInvoiceAsync(long id, CancellationToken cancellationToken)
    {
        var meta = await _legacy.InvoiceHs
            .Where(i => i.Id == id)
            .Select(i => new { i.Invoiceno, i.Company, i.Customer })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (meta is null
            || !long.TryParse(meta.Company, NumberStyles.Integer, CultureInfo.InvariantCulture, out var companyId)
            || !_company.Accessible.Contains(companyId))
        {
            return null;
        }

        return new VisibleInvoice(companyId, (meta.Invoiceno ?? string.Empty).Trim(), meta.Customer);
    }

    private async Task<string> InvoiceCompanyNameAsync(long companyId, CancellationToken cancellationToken) =>
        await _db.Companies
            .Where(c => c.Id == companyId)
            .Select(c => c.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? "SMARTNET";

    /// <summary>The covering message. Fixed, for the reason the job sheet's is.</summary>
    private static (string Subject, string Body) InvoiceMessage(string number, string companyName) =>
        ($"Invoice {number} — {companyName}",
         $"""
          <p>Dear Customer,</p>
          <p>Please find attached invoice <strong>{number}</strong>.</p>
          <p>Please quote the invoice number with any payment.</p>
          <p>Thank you,<br />{companyName}</p>
          """);

    /// <summary>An invoice the caller may see: its company, its number and its customer code.</summary>
    private sealed record VisibleInvoice(long CompanyId, string Number, string? CustomerCode);
}
