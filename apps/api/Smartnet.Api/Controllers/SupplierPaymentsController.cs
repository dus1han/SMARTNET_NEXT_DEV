using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Smartnet.Api.Auditing;
using Smartnet.Api.Auth;
using Smartnet.Api.Contracts;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Identity;
using Smartnet.Infrastructure.Persistence;
using Smartnet.Infrastructure.Reporting;

namespace Smartnet.Api.Controllers;

/// <summary>
/// Supplier payments — the money-out module (Phase 7).
/// </summary>
/// <remarks>
/// A payment is money paid to a supplier, <b>allocated across one or more open supplier invoices</b> — the
/// payables mirror of customer receipts. Each allocation is a payables-ledger <c>Payment</c> entry (the truth,
/// from which the outstanding is derived), dual-writing the legacy <c>supplier_inv_pay</c> row and
/// <c>paymentstat</c>. Idempotent, voidable through a compensating entry. It settles new and adopted-legacy
/// supplier invoices alike.
/// </remarks>
[ApiController]
[Route("api/supplier-payments")]
public sealed class SupplierPaymentsController : ControllerBase
{
    private readonly ISupplierPaymentCreator _creator;
    private readonly ISupplierPaymentVoider _voider;
    private readonly ICompanyContext _company;
    private readonly SmartnetDbContext _db;
    private readonly SmartnetLegacyDbContext _legacy;

    public SupplierPaymentsController(
        ISupplierPaymentCreator creator,
        ISupplierPaymentVoider voider,
        ICompanyContext company,
        SmartnetDbContext db,
        SmartnetLegacyDbContext legacy)
    {
        _creator = creator;
        _voider = voider;
        _company = company;
        _db = db;
        _legacy = legacy;
    }

    /// <summary>A supplier's open invoices — the picker a payment is allocated over. New and legacy alike, from the ledger.</summary>
    [HttpGet("outstanding")]
    [RequirePermission(Permissions.SupplierInvoice)]
    public async Task<ActionResult<IReadOnlyList<OutstandingSupplierInvoiceLine>>> Outstanding(
        [FromQuery] long supplierId, CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();
        var accessibleText = accessible.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();

        // Derived outstanding per invoice, in one grouped query over the payables ledger.
        var ledgerRows = await _db.PayablesLedger
            .Where(e => e.SupplierId == supplierId && e.SupplierInvoiceId != null)
            .GroupBy(e => e.SupplierInvoiceId!.Value)
            .Select(g => new { InvoiceId = g.Key, Outstanding = g.Sum(e => e.Amount) })
            .Where(x => x.Outstanding > 0m)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (ledgerRows.Count == 0)
        {
            return Ok(Array.Empty<OutstandingSupplierInvoiceLine>());
        }

        var outstanding = ledgerRows.ToDictionary(r => r.InvoiceId, r => r.Outstanding);
        var ids = outstanding.Keys.ToList();

        var lines = new List<OutstandingSupplierInvoiceLine>();

        // New invoices carry typed columns; read them from this app's entity.
        var newInvoices = await _db.SupplierInvoices
            .IgnoreQueryFilters()
            .Where(s => ids.Contains(s.Id) && s.DataOrigin == "new" && s.DeletedAt == null)
            .Select(s => new { s.Id, s.SupplierReference, s.Date, s.Amount, s.CompanyId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var s in newInvoices.Where(s => s.CompanyId != null && accessible.Contains(s.CompanyId!.Value)))
        {
            lines.Add(new OutstandingSupplierInvoiceLine(
                s.Id, s.SupplierReference ?? $"#{s.Id}", s.Date, s.Amount, outstanding[s.Id], "new"));
        }

        // Legacy invoices keep their values in varchar columns — read them from the legacy model.
        var legacyInvoices = await _legacy.SupplierInvoices
            .Where(h => ids.Contains(h.Id) && h.DataOrigin != "new")
            .Select(h => new { h.Id, h.Invno, h.Invdate, h.Amount, h.Company })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var h in legacyInvoices.Where(h => h.Company != null && accessibleText.Contains(h.Company!)))
        {
            lines.Add(new OutstandingSupplierInvoiceLine(
                h.Id, h.Invno ?? $"#{h.Id}", LegacyValue.Date(h.Invdate) ?? DateOnly.MinValue,
                LegacyValue.Money(h.Amount), outstanding[h.Id], "legacy"));
        }

        return Ok(lines.OrderBy(l => l.Date).ThenBy(l => l.Reference).ToList());
    }

    /// <summary>
    /// The cheques in the register a payment to this supplier can be made with — in the company, not yet
    /// tied to any payment or expense, and made out to this supplier or entered as manual cheques.
    /// </summary>
    /// <remarks>
    /// Gated by the supplier-payment permission rather than the cheques one: this is part of recording a
    /// payment, and it shows only what the payment screen needs to pick from.
    /// </remarks>
    [HttpGet("available-cheques")]
    [RequirePermission(Permissions.SupplierInvoice)]
    public async Task<ActionResult<IReadOnlyList<AvailableSupplierCheque>>> AvailableCheques(
        [FromQuery] long companyId, [FromQuery] long supplierId, CancellationToken cancellationToken)
    {
        if (!_company.Accessible.Contains(companyId))
        {
            return Ok(Array.Empty<AvailableSupplierCheque>());
        }

        var cheques = await _db.Cheques
            .Where(c => c.CompanyId == companyId
                && c.SourceType == null
                && (c.Status == ChequeStatus.Issued || c.Status == ChequeStatus.Realized)
                && (c.SupplierId == supplierId || c.SupplierId == null))
            .OrderByDescending(c => c.ChequeDate)
            .ThenByDescending(c => c.Id)
            .Select(c => new AvailableSupplierCheque(
                c.Id, c.ChequeNumber, c.Bank, c.ChequeDate, c.DueDate, c.Amount, c.PayTo, c.EntryType))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Ok(cheques);
    }

    /// <summary>Every supplier payment the caller may see, newest first.</summary>
    [HttpGet]
    [RequirePermission(Permissions.SupplierInvoice)]
    public async Task<ActionResult<PagedResult<SupplierPaymentSummary>>> List(
        [FromQuery] PageRequest paging,
        CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();
        var accessibleText = PageRequest.AsText(accessible);

        // Two different tables again — supplier_payments for what this app records, supplier_inv_pay
        // for the pre-cutover history — so the order is decided across both before a page is taken.
        // Paging one table and then merging would drop or repeat rows depending on how they interleave.
        //
        // A legacy row is listed with a negative id (display-only, and it must not collide with a real
        // payment id), so the sign of an id says which table to read it back from.
        List<string> searchCodes = [];
        List<long> searchSupplierIds = [];

        if (paging.LikePattern is { } pattern)
        {
            var matched = await _db.Suppliers
                .Where(s => EF.Functions.Like(s.Name, pattern))
                .Select(s => new { s.Id, s.Code })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            searchCodes = matched.Where(m => m.Code != null).Select(m => m.Code!).ToList();
            searchSupplierIds = matched.Select(m => m.Id).ToList();
        }

        var term = paging.LikePattern;

        // --- legacy keys ---------------------------------------------------------------------------
        // supplier_inv_pay carries no company and no amount; both come from the invoice it settled, and
        // supinvid is a varchar, so the link is resolved here rather than in the query.
        var legacyRaw = await _legacy.SupplierInvPays
            .Where(p => p.DataOrigin != "new" && (term == null || EF.Functions.Like(p.Referenceno!, term)))
            .Select(p => new { p.Id, p.Supinvid, p.Paiddate })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var parsed = legacyRaw
            .Select(p => new
            {
                p.Id,
                InvId = long.TryParse(p.Supinvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null,
                p.Paiddate,
            })
            .Where(p => p.InvId != null)
            .ToList();

        var invIds = parsed.Select(p => p.InvId!.Value).Distinct().ToList();
        var invoiceScope = (await _legacy.SupplierInvoices
                .Where(h => invIds.Contains(h.Id))
                .Select(h => new { h.Id, h.Company, h.Supcode })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .Where(h => h.Company != null && accessibleText.Contains(h.Company))
            .ToDictionary(h => h.Id);

        var legacyKeys = parsed
            .Where(p => invoiceScope.ContainsKey(p.InvId!.Value))
            // A name search matches through the invoice, since the payment row has no supplier of its own.
            .Where(p => term == null
                        || searchCodes.Count == 0
                        || (invoiceScope[p.InvId!.Value].Supcode is { } code && searchCodes.Contains(code)))
            .Select(p => (Id: (long)-p.Id, Date: LegacyValue.Date(p.Paiddate) ?? DateOnly.MinValue))
            .ToList();

        // --- new keys ------------------------------------------------------------------------------
        var newKeys = (await _db.SupplierPayments
                .Where(p => p.CompanyId != null && accessible.Contains(p.CompanyId.Value)
                            && (term == null
                                || EF.Functions.Like(p.Reference!, term)
                                || searchSupplierIds.Contains(p.SupplierId)))
                .Select(p => new { p.Id, p.Date })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .Select(k => (Id: k.Id, Date: k.Date))
            .ToList();

        var keys = legacyKeys
            .Concat(newKeys)
            // Id is the tiebreaker so the order is total; without it, payments sharing a date swap
            // places between requests and paging shows some twice while missing others.
            .OrderByDescending(k => k.Date)
            .ThenByDescending(k => k.Id)
            .ToList();

        var pageIds = keys.Skip(paging.Skip).Take(paging.SafePageSize).Select(k => k.Id).ToList();
        var rows = await HydrateAsync(pageIds, cancellationToken).ConfigureAwait(false);

        return Ok(new PagedResult<SupplierPaymentSummary>(rows, keys.Count, paging.SafePage, paging.SafePageSize));
    }

    /// <summary>Reads one page of ids back into rows, preserving the order the merge decided.</summary>
    /// <remarks>
    /// Negative ids are legacy settlements, positive ones are payments this app recorded. Each side is
    /// queried for the handful of ids on the page rather than the whole table, and the order is
    /// reapplied at the end because two independent reads cannot preserve an interleaved order.
    /// </remarks>
    private async Task<List<SupplierPaymentSummary>> HydrateAsync(
        List<long> pageIds,
        CancellationToken cancellationToken)
    {
        if (pageIds.Count == 0)
        {
            return [];
        }

        var byId = new Dictionary<long, SupplierPaymentSummary>();

        var newIds = pageIds.Where(id => id > 0).ToList();
        if (newIds.Count > 0)
        {
            var payments = await _db.SupplierPayments
                .Where(p => newIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Date, p.SupplierId, p.Amount, p.Method, p.Reference, Invoices = p.Allocations.Count })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var supplierIds = payments.Select(p => p.SupplierId).Distinct().ToList();
            var names = await _db.Suppliers
                .Where(s => supplierIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken)
                .ConfigureAwait(false);

            foreach (var p in payments)
            {
                byId[p.Id] = new SupplierPaymentSummary(
                    p.Id, p.Date, names.GetValueOrDefault(p.SupplierId), p.Amount, p.Method, p.Reference, p.Invoices, "new");
            }
        }

        var legacyIds = pageIds.Where(id => id < 0).Select(id => (int)-id).ToList();
        if (legacyIds.Count > 0)
        {
            var pays = await _legacy.SupplierInvPays
                .Where(p => legacyIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Supinvid, p.Paiddate, p.Referenceno, p.PayMethod })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var invIds = pays
                .Select(p => long.TryParse(p.Supinvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null)
                .Where(v => v != null).Select(v => v!.Value).Distinct().ToList();

            var invoices = (await _legacy.SupplierInvoices
                    .Where(h => invIds.Contains(h.Id))
                    .Select(h => new { h.Id, h.Supcode, h.Amount })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .ToDictionary(i => i.Id);

            var codes = invoices.Values.Select(i => i.Supcode).Where(c => c != null).Select(c => c!).Distinct().ToList();
            var namesByCode = (await _db.Suppliers
                    .Where(s => s.Code != null && codes.Contains(s.Code))
                    .Select(s => new { s.Code, s.Name })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .ToDictionary(s => s.Code!, s => s.Name, StringComparer.Ordinal);

            foreach (var p in pays)
            {
                var invId = long.TryParse(p.Supinvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;
                if (invId is null || !invoices.TryGetValue(invId.Value, out var inv)) continue;

                // A legacy settlement carries no amount of its own; the invoices is the best available,
                // which is what the surviving legacy report shows too.
                byId[-p.Id] = new SupplierPaymentSummary(
                    -p.Id,
                    LegacyValue.Date(p.Paiddate) ?? DateOnly.MinValue,
                    inv.Supcode is not null ? namesByCode.GetValueOrDefault(inv.Supcode) : null,
                    LegacyValue.Money(inv.Amount),
                    p.PayMethod,
                    p.Referenceno,
                    1,
                    "legacy");
            }
        }

        return pageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    /// <summary>One supplier payment in full — its per-invoice allocations.</summary>
    [HttpGet("{id:long}")]
    [RequirePermission(Permissions.SupplierInvoice)]
    public async Task<ActionResult<SupplierPaymentDetail>> Get(long id, CancellationToken cancellationToken)
    {
        var accessible = _company.Accessible.ToList();

        // A legacy payment is listed with a negative id (supplier_inv_pay.id); it settled a single invoice.
        if (id < 0)
        {
            return await LegacyPaymentDetail(-id, accessible, cancellationToken).ConfigureAwait(false);
        }

        var payment = await _db.SupplierPayments
            .Include(p => p.Allocations)
            .FirstOrDefaultAsync(
                p => p.Id == id && p.CompanyId != null && accessible.Contains(p.CompanyId.Value),
                cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            return NotFound();
        }

        var supplier = await _db.Suppliers
            .Where(s => s.Id == payment.SupplierId)
            .Select(s => new { s.Name, s.Code })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var companyName = payment.CompanyId is { } cid
            ? await _db.Companies.Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var invoiceIds = payment.Allocations.Select(a => a.SupplierInvoiceId).Distinct().ToList();
        var legacyInfo = (await _legacy.SupplierInvoices
            .Where(h => invoiceIds.Contains(h.Id))
            .Select(h => new { h.Id, h.Invno, h.Invdate, h.Amount })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(h => h.Id);
        var newInfo = (await _db.SupplierInvoices
            .IgnoreQueryFilters()
            .Where(s => invoiceIds.Contains(s.Id) && s.DataOrigin == "new")
            .Select(s => new { s.Id, s.SupplierReference, s.Date, s.Amount })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(s => s.Id);

        var allocations = payment.Allocations
            .Select(a =>
            {
                newInfo.TryGetValue(a.SupplierInvoiceId, out var ni);
                legacyInfo.TryGetValue(a.SupplierInvoiceId, out var li);
                var reference = ni?.SupplierReference ?? li?.Invno;
                DateOnly? invoiceDate = ni is not null ? ni.Date : LegacyValue.Date(li?.Invdate);
                var invoiceAmount = ni is not null ? ni.Amount : LegacyValue.Money(li?.Amount);
                return new SupplierPaymentAllocationLine(a.SupplierInvoiceId, reference, invoiceDate, invoiceAmount, a.Amount);
            })
            .ToList();

        return Ok(new SupplierPaymentDetail(
            payment.Id, payment.Date, companyName, supplier?.Name, supplier?.Code,
            payment.Amount, payment.Method, payment.Reference, payment.RowVersion, allocations, "new"));
    }

    /// <summary>A pre-cutover legacy supplier payment (one <c>supplier_inv_pay</c> row) as a payment detail — the single invoice it settled.</summary>
    private async Task<ActionResult<SupplierPaymentDetail>> LegacyPaymentDetail(
        long payId, List<long> accessible, CancellationToken cancellationToken)
    {
        var accessibleText = accessible.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToHashSet();

        var pay = await _legacy.SupplierInvPays
            .Where(p => p.Id == (int)payId)
            .Select(p => new { p.Supinvid, p.Paiddate, p.Referenceno, p.PayMethod })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (pay is null || !long.TryParse(pay.Supinvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var invId))
        {
            return NotFound();
        }

        var inv = await _legacy.SupplierInvoices
            .Where(h => h.Id == invId)
            .Select(h => new { h.Id, h.Invno, h.Invdate, h.Supcode, h.Amount, h.Company })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (inv is null || inv.Company is null || !accessibleText.Contains(inv.Company))
        {
            return NotFound();
        }

        var supplier = inv.Supcode is null
            ? null
            : await _db.Suppliers.Where(s => s.Code == inv.Supcode).Select(s => new { s.Name, s.Code }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var companyName = long.TryParse(inv.Company, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cid)
            ? await _db.Companies.Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var amount = LegacyValue.Money(inv.Amount);
        var allocations = new List<SupplierPaymentAllocationLine>
        {
            new(inv.Id, inv.Invno, LegacyValue.Date(inv.Invdate), amount, amount),
        };

        return Ok(new SupplierPaymentDetail(
            -payId, LegacyValue.Date(pay.Paiddate) ?? DateOnly.MinValue, companyName,
            supplier?.Name ?? inv.Supcode, supplier?.Code ?? inv.Supcode, amount, pay.PayMethod, pay.Referenceno, 0, allocations, "legacy"));
    }

    /// <summary>The pre-cutover legacy supplier payments (supplier_inv_pay, data_origin NULL), joined for supplier + amount.</summary>
    private async Task<List<SupplierPaymentSummary>> LegacySupplierPayments(CancellationToken cancellationToken)
    {
        var accessibleText = _company.Accessible.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();

        // != "new" is null-aware in EF (matches NULL and 'legacy'), so it is exactly the pre-cutover rows.
        var legacyPays = await _legacy.SupplierInvPays
            .Where(p => p.DataOrigin != "new")
            .Select(p => new { p.Id, p.Supinvid, p.Paiddate, p.Referenceno, p.PayMethod })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (legacyPays.Count == 0)
        {
            return [];
        }

        var pays = legacyPays
            .Select(p => new
            {
                p.Id,
                InvId = long.TryParse(p.Supinvid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null,
                p.Paiddate,
                p.Referenceno,
                p.PayMethod,
            })
            .Where(p => p.InvId != null)
            .ToList();

        var invIds = pays.Select(p => p.InvId!.Value).Distinct().ToList();
        var invoices = await _legacy.SupplierInvoices
            .Where(h => invIds.Contains(h.Id))
            .Select(h => new { h.Id, h.Supcode, h.Amount, h.Company })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var invById = invoices.ToDictionary(i => i.Id);

        var supcodes = invoices.Select(i => i.Supcode).Where(c => c != null).Distinct().ToList();
        var namesByCode = (await _db.Suppliers
            .Where(s => s.Code != null && supcodes.Contains(s.Code))
            .Select(s => new { s.Code, s.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(s => s.Code!, s => s.Name);

        var rows = new List<SupplierPaymentSummary>();
        foreach (var p in pays)
        {
            if (!invById.TryGetValue(p.InvId!.Value, out var inv)) continue;
            if (inv.Company is null || !accessibleText.Contains(inv.Company)) continue;

            rows.Add(new SupplierPaymentSummary(
                -p.Id, // negative id: legacy rows are display-only, and it avoids colliding with a new payment's id
                LegacyValue.Date(p.Paiddate) ?? DateOnly.MinValue,
                inv.Supcode is not null ? namesByCode.GetValueOrDefault(inv.Supcode) : null,
                LegacyValue.Money(inv.Amount),
                p.PayMethod,
                p.Referenceno,
                1,
                "legacy"));
        }

        return rows;
    }

    /// <summary>Record a supplier payment — allocated across open invoices; posts Payment entries and dual-writes the legacy shadow.</summary>
    [HttpPost]
    [RequirePermission(Permissions.SupplierInvoice)]
    public async Task<ActionResult<SupplierPaymentCreatedResponse>> Create(
        CreateSupplierPaymentRequest request, CancellationToken cancellationToken)
    {
        if (!_company.Accessible.Contains(request.CompanyId))
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, title: "You cannot record a payment in that company.");
        }

        try
        {
            var created = await _creator.CreateAsync(
                new NewSupplierPayment(
                    request.CompanyId, request.SupplierId, request.Date, request.Method, request.Reference,
                    request.IdempotencyKey,
                    request.Allocations.Select(a => new NewSupplierPaymentAllocation(a.SupplierInvoiceId, a.Amount)).ToList(),
                    request.ChequeBank, request.ChequeNumber, request.ChequeDate, request.ChequeDueDate,
                    request.ExistingChequeId),
                cancellationToken).ConfigureAwait(false);

            return Ok(new SupplierPaymentCreatedResponse(created.Id, created.Amount, created.AlreadyExisted));
        }
        catch (SupplierPaymentAllocationExceedsOutstandingException over)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: over.Message);
        }
        catch (SupplierPaymentInvoiceMismatchException mismatch)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: mismatch.Message);
        }
        catch (SupplierPaymentChequeUnavailableException unavailable)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: unavailable.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Two payments raced for the same register cheque and this one lost; nothing was saved.
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "That cheque was just used by another payment. Pick another cheque and try again.");
        }
    }

    /// <summary>Void a supplier payment — soft, reason-gated; reverses each allocation through a compensating entry.</summary>
    [HttpDelete("{id:long}")]
    [RequirePermission(Permissions.SupplierInvoice)]
    [RequireChangeReason]
    public async Task<IActionResult> Delete(long id, [FromQuery] int expectedRowVersion, CancellationToken cancellationToken)
    {
        // A negative id is a settlement the old system made: the lists show supplier_inv_pay rows under
        // -id, because they have no supplier_payments row of their own to be identified by.
        if (id < 0)
        {
            return await VoidLegacyAsync(-id, cancellationToken).ConfigureAwait(false);
        }

        var accessible = _company.Accessible.ToList();
        var companyId = await _db.SupplierPayments
            .IgnoreQueryFilters()
            .Where(p => p.Id == id && p.DeletedAt == null)
            .Select(p => p.CompanyId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (companyId is null || !accessible.Contains(companyId.Value))
        {
            return NotFound();
        }

        try
        {
            await _voider.VoidAsync(id, expectedRowVersion, cancellationToken).ConfigureAwait(false);
            return NoContent();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This payment was changed by someone else. Reload and try again.");
        }
    }

    /// <summary>
    /// Voids a settlement the old system made, guarded by the company that owns its invoice.
    /// </summary>
    /// <remarks>
    /// No row_version to check: a legacy settlement is a row in the old table, not a document this app
    /// versions. It can only be voided once — a second attempt finds the row gone.
    /// </remarks>
    private async Task<IActionResult> VoidLegacyAsync(long legacyPaymentId, CancellationToken cancellationToken)
    {
        var accessibleText = _company.Accessible
            .Select(c => c.ToString(CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);

        // supplier_inv_pay.supinvid is a varchar holding the invoice's id, so the join is made in SQL
        // rather than LINQ — the two sides are not the same CLR type.
        var company = await _db.Database
            .SqlQuery<string?>(
                $"""
                SELECT si.`company` AS Value
                FROM `supplier_inv_pay` p
                JOIN `supplier_invoice` si ON si.`id` = p.`supinvid`
                WHERE p.`id` = {legacyPaymentId}
                """)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (company is null || !accessibleText.Contains(company))
        {
            return NotFound();
        }

        try
        {
            await _voider.VoidLegacyAsync(legacyPaymentId, cancellationToken).ConfigureAwait(false);
            return NoContent();
        }
        catch (InvalidOperationException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
        }
    }
}
