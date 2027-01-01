using Smartnet.Api.Contracts;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Reporting;
using Cheque = Smartnet.Infrastructure.Entities.Cheque;
using Smartnet.Infrastructure.Reporting;

namespace Smartnet.Api.Reporting;

/// <summary>
/// The cheques report — <c>cheques</c> by period, on the spine. It also quietly fixes two legacy export
/// faults by construction: created-by / created-at / printed-at each get their own field (the legacy
/// export wrote all three into one cell, so only the last survived), and the amount-in-words is derived
/// from the parsed amount rather than read from the <c>inwords</c> column the report never filled.
/// </summary>
public static class ChequeReport
{
    /// <param name="filter">
    /// <c>realized</c>, <c>future</c>, <c>due</c> or <c>returned</c>; anything else is every cheque.
    /// </param>
    /// <remarks>
    /// The period means what the filter makes it mean. Realized cheques are those the bank paid in it. Future
    /// and due cheques are a position as of today, so the period is ignored: a cheque post-dated to May would
    /// otherwise be missing from "future cheques" whenever this month was selected, which is the default.
    /// </remarks>
    public static ChequeReportResponse Build(
        IReadOnlyList<Cheque> cheques, ReportPeriod period, string? filter = null, DateOnly today = default)
    {
        bool InPeriod(DateOnly? date) =>
            (period.From is null || date >= period.From) && (period.To is null || date <= period.To);

        bool IsFuture(ChequeRow r) => r.Status == ChequeStatus.Issued && r.DueDate > today;
        bool IsDue(ChequeRow r) => r.Status == ChequeStatus.Issued && !IsFuture(r);

        var all = cheques.Where(c => c.DeletedAt is null).Select(c => (Cheque: c, Row: Row(c)));

        var matching = filter switch
        {
            // Assumed realized when tracking began: no date was recorded, so its due date stands in.
            "realized" => all.Where(x => x.Row.Status == ChequeStatus.Realized && InPeriod(x.Row.RealizedOn ?? x.Row.DueDate)),
            "future" => all.Where(x => IsFuture(x.Row)),
            "due" => all.Where(x => IsDue(x.Row)),
            "returned" => all.Where(x => x.Row.Status is ChequeStatus.Returned or ChequeStatus.Cancelled
                && period.ContainsIso(x.Cheque.Chequedate)),
            _ => all.Where(x => period.ContainsIso(x.Cheque.Chequedate)),
        };

        var rows = matching
            .Select(x => x.Row)
            .OrderByDescending(r => r.ChequeDate ?? DateOnly.MinValue) // legacy shows newest cheques first
            .ThenByDescending(r => r.Id)
            .ToList();

        return new ChequeReportResponse(
            Total: rows.Sum(r => r.Amount),
            RealizedTotal: rows.Where(r => r.Status == ChequeStatus.Realized).Sum(r => r.Amount),
            FutureTotal: rows.Where(IsFuture).Sum(r => r.Amount),
            DueTotal: rows.Where(IsDue).Sum(r => r.Amount),
            Count: rows.Count,
            FlaggedCount: rows.Count(r => r.HasDataIssue),
            Rows: rows);
    }

    private static ChequeRow Row(Cheque c)
    {
        var amount = LegacyValue.Money(c.Amount, out var amountOk);
        var chequeDate = LegacyValue.Date(c.Chequedate);
        var dateOk = string.IsNullOrWhiteSpace(c.Chequedate) || chequeDate is not null;

        return new ChequeRow(
            Id: c.Id,
            ChequeDate: chequeDate,
            DueDate: LegacyValue.Date(c.Duedate),
            PayTo: c.Payto,
            Amount: amount,
            AmountInWords: AmountInWords.Of(amount),
            Bank: c.Bank,
            ChequeNo: c.Chkno,
            CreatedBy: c.Createdby,
            CreatedAt: c.Createddt,
            PrintedAt: c.Printeddt,
            HasDataIssue: !amountOk || !dateOk,
            Status: c.Status,
            RealizedOn: c.RealizedOn);
    }
}
