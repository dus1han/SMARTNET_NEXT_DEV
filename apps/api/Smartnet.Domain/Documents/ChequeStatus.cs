namespace Smartnet.Domain.Documents;

/// <summary>Where an issued cheque stands with the bank.</summary>
public static class ChequeStatus
{
    /// <summary>Written and handed over; the bank has not paid it.</summary>
    public const string Issued = "Issued";

    /// <summary>The bank has paid it.</summary>
    public const string Realized = "Realized";

    /// <summary>The bank refused it, or it was stopped. What it paid is owed again.</summary>
    public const string Returned = "Returned";

    /// <summary>The payment it was raised for was voided, so it will never be presented.</summary>
    public const string Cancelled = "Cancelled";
}

/// <summary>The cheque is not in a state that allows what was asked of it. The message is for the user.</summary>
public sealed class ChequeStateException(string message) : Exception(message);

/// <summary>Records what the bank did with a cheque this business wrote.</summary>
public interface IChequeRealizer
{
    /// <summary>The bank paid it: the money moves out of Uncleared Cheques and out of the bank, on that day.</summary>
    Task RealizeAsync(long chequeId, DateOnly realizedOn, int expectedRowVersion, CancellationToken cancellationToken = default);

    /// <summary>It was marked realized by mistake: back to issued.</summary>
    Task UndoRealizeAsync(long chequeId, int expectedRowVersion, CancellationToken cancellationToken = default);

    /// <summary>The bank returned it, or it was stopped: the payment it made is voided, so the bill is owed again.</summary>
    Task ReturnAsync(long chequeId, int expectedRowVersion, CancellationToken cancellationToken = default);
}
