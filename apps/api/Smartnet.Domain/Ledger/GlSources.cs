namespace Smartnet.Domain.Ledger;

/// <summary>
/// The <c>source_type</c> of a GL entry — which kind of money event raised it. One event of a kind posts
/// exactly once (the (source_type, source_id) idempotency key), and a void posts a distinct reversing entry.
/// The historical backfill uses the same strings, so a re-run never double-posts a live event.
/// </summary>
public static class GlSources
{
    public const string Invoice = "Invoice";

    /// <summary>What an edit changed about an invoice's posting. Keyed on the document version the edit
    /// wrote, because one invoice may be edited many times and each edit posts its own entry.</summary>
    public const string InvoiceEdit = "InvoiceEdit";

    public const string InvoiceVoid = "InvoiceVoid";
    public const string CreditNote = "CreditNote";
    public const string CreditNoteVoid = "CreditNoteVoid";
    public const string CustomerReceipt = "CustomerReceipt";
    public const string CustomerReceiptVoid = "CustomerReceiptVoid";
    public const string ReceivableSuspension = "ReceivableSuspension";
    public const string ReceivableReinstatement = "ReceivableReinstatement";
    public const string SupplierInvoice = "SupplierInvoice";
    public const string SupplierInvoiceVoid = "SupplierInvoiceVoid";
    public const string SupplierPayment = "SupplierPayment";
    public const string SupplierPaymentVoid = "SupplierPaymentVoid";

    /// <summary>The bank paying a cheque this business wrote. Keyed on the cheque.</summary>
    public const string ChequeRealized = "ChequeRealized";

    /// <summary>A realization that turned out to be a mistake, and the entry reversing it. Both keyed on the former.</summary>
    public const string ChequeRealizedUndone = "ChequeRealizedUndone";
    public const string ChequeRealizedUndo = "ChequeRealizedUndo";
    public const string PayablesPayment = "PayablesPayment";
    public const string Expense = "Expense";
    public const string ExpenseVoid = "ExpenseVoid";
    public const string ExpensePayment = "ExpensePayment";
    public const string ExpensePaymentVoid = "ExpensePaymentVoid";

    /// <summary>A historical customer payment, posted by the Phase 8 backfill from the legacy <c>payments</c>
    /// table (keyed on the payment row id).</summary>
    public const string LegacyPayment = "LegacyPayment";

    /// <summary>A payment recorded to correct a "paid, no payment" data exception (LEGACY-DATA-POLICY §4).
    /// Keyed on the invoice, so one such correction posts per invoice.</summary>
    public const string DataExceptionPayment = "DataExceptionPayment";
}
