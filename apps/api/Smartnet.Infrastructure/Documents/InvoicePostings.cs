using Microsoft.EntityFrameworkCore;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Ledger;
using Smartnet.Domain.Settings;
using Smartnet.Infrastructure.Persistence;

namespace Smartnet.Infrastructure.Documents;

/// <summary>How an invoice stands in the general ledger — shared by its creation, its edits and its void.</summary>
internal static class InvoicePostings
{
    /// <summary>
    /// Dr Cash/Receivable, Cr Sales + Output VAT. A cash invoice is settled at issue, so its debit lands on
    /// Cash; a credit invoice's on Accounts Receivable (a later receipt then moves it to Cash/Bank). Zero VAT
    /// lines are dropped by the posting engine.
    /// </summary>
    public static IReadOnlyList<GlPostingLine> Lines(Invoice invoice) =>
    [
        invoice.Type == InvoiceType.Cash ? GlChart.Cash(invoice.Total, 0m) : GlChart.Receivable(invoice.Total, 0m),
        GlChart.Sales(0m, invoice.NetTotal),
        GlChart.OutputVat(0m, invoice.TaxAmount),
    ];

    /// <summary>Every entry the invoice itself has posted: the sale, its edits, and a void. Not its receipts.</summary>
    public static IQueryable<GlEntry> EntriesOf(SmartnetDbContext db, long invoiceId)
    {
        var versions = db.DocumentVersions
            .Where(v => v.DocType == DocumentTypes.Invoice && v.DocId == invoiceId)
            .Select(v => v.Id);

        return db.GlEntries.Where(e =>
            ((e.SourceType == GlSources.Invoice || e.SourceType == GlSources.InvoiceVoid) && e.SourceId == invoiceId)
            || (e.SourceType == GlSources.InvoiceEdit && versions.Contains(e.SourceId)));
    }
}
