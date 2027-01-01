using Microsoft.EntityFrameworkCore;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Ledger;
using Smartnet.Infrastructure.Persistence;

namespace Smartnet.Infrastructure.Documents;

/// <summary>
/// How a payment made by cheque stands in the general ledger.
/// </summary>
/// <remarks>
/// A cheque credits Uncleared Cheques when it is written and Bank only when the bank pays it, so the bank
/// balance is what the statement says rather than what it will say once every cheque is presented. Payments
/// recorded before this existed credited Bank outright; nothing is held for those, so realizing one posts
/// nothing and the money is not spent twice.
/// </remarks>
internal static class ChequePostings
{
    public static bool IsCheque(string? method) => string.Equals(method, "Cheque", StringComparison.OrdinalIgnoreCase);

    /// <summary>The credit side of a payment. A cheque the bank has already paid has nothing left to clear.</summary>
    public static GlPostingLine MoneyOut(string? method, decimal amount, bool alreadyRealized = false) =>
        IsCheque(method) && !alreadyRealized
            ? GlChart.UnclearedCheques(0m, amount)
            : GlChart.CashOrBank(method, 0m, amount);

    /// <summary>
    /// Everything a payment has posted, including its cheque being paid by the bank. The payment's own
    /// source names are the cheque's too (<see cref="ChequeSource"/>).
    /// </summary>
    public static IQueryable<GlEntry> EntriesOf(SmartnetDbContext db, string paymentSource, long paymentId)
    {
        var cheques = db.Cheques
            .Where(c => c.SourceType == paymentSource && c.SourceId == paymentId)
            .Select(c => c.Id);

        return db.GlEntries.Where(e =>
            (e.SourceType == paymentSource && e.SourceId == paymentId)
            || (e.SourceType == GlSources.ChequeRealized && cheques.Contains(e.SourceId)));
    }

    /// <summary>What a cheque's payment still holds in Uncleared Cheques — zero once realized, or if it never did.</summary>
    public static async Task<decimal> UnclearedAsync(SmartnetDbContext db, Cheque cheque, CancellationToken cancellationToken)
    {
        if (cheque.SourceType is not { } source || cheque.SourceId is not { } sourceId)
        {
            return 0m; // a manual cheque is a record only: nothing was ever posted for it
        }

        var entries = EntriesOf(db, source, sourceId).Select(e => e.Id);

        return await (
            from l in db.GlLines
            join a in db.GlAccounts on l.AccountId equals a.Id
            where l.GlEntryId != null && entries.Contains(l.GlEntryId.Value) && a.Code == GlAccountCodes.UnclearedCheques
            select (decimal?)(l.Credit - l.Debit))
            .SumAsync(cancellationToken)
            .ConfigureAwait(false) ?? 0m;
    }

    /// <summary>A voided payment's cheque will never be presented.</summary>
    public static async Task CancelChequesAsync(SmartnetDbContext db, string paymentSource, long paymentId, CancellationToken cancellationToken)
    {
        var cheques = await db.Cheques
            .Where(c => c.SourceType == paymentSource && c.SourceId == paymentId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var cheque in cheques)
        {
            cheque.Status = ChequeStatus.Cancelled;
            cheque.RealizedOn = null;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
