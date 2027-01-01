using Microsoft.EntityFrameworkCore;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Ledger;
using Smartnet.Infrastructure.Persistence;

namespace Smartnet.Infrastructure.Documents;

/// <inheritdoc cref="IChequeRealizer"/>
public sealed class ChequeRealizer : IChequeRealizer
{
    private readonly SmartnetDbContext _db;
    private readonly ISupplierPaymentVoider _supplierPayments;
    private readonly IExpensePayments _expensePayments;
    private readonly IGeneralLedger _gl;
    private readonly TimeProvider _time;

    public ChequeRealizer(
        SmartnetDbContext db,
        ISupplierPaymentVoider supplierPayments,
        IExpensePayments expensePayments,
        IGeneralLedger gl,
        TimeProvider time)
    {
        _db = db;
        _supplierPayments = supplierPayments;
        _expensePayments = expensePayments;
        _gl = gl;
        _time = time;
    }

    public async Task RealizeAsync(long chequeId, DateOnly realizedOn, int expectedRowVersion, CancellationToken cancellationToken = default)
    {
        // A day's grace: the server counts in UTC, and it is already tomorrow where the users are.
        if (realizedOn > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(1))
        {
            throw new ChequeStateException("A cheque cannot be realized on a future date.");
        }

        var cheque = await LoadAsync(chequeId, expectedRowVersion, cancellationToken).ConfigureAwait(false);
        if (cheque.Status != ChequeStatus.Issued)
        {
            throw new ChequeStateException($"This cheque is already {Lower(cheque.Status)}.");
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        cheque.Status = ChequeStatus.Realized;
        cheque.RealizedOn = realizedOn;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var uncleared = await ChequePostings.UnclearedAsync(_db, cheque, cancellationToken).ConfigureAwait(false);
        if (uncleared != 0m && cheque.CompanyId is { } companyId)
        {
            await _gl.PostAsync(new GlPosting(
                companyId, realizedOn, GlSources.ChequeRealized, cheque.Id, $"Cheque {cheque.ChequeNumber} realized",
                [
                    GlChart.UnclearedCheques(uncleared, 0m),
                    GlChart.Bank(0m, uncleared),
                ]), cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UndoRealizeAsync(long chequeId, int expectedRowVersion, CancellationToken cancellationToken = default)
    {
        var cheque = await LoadAsync(chequeId, expectedRowVersion, cancellationToken).ConfigureAwait(false);
        if (cheque.Status != ChequeStatus.Realized)
        {
            throw new ChequeStateException("This cheque is not marked as realized.");
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        cheque.Status = ChequeStatus.Issued;
        cheque.RealizedOn = null;

        // Nothing leaves the ledger: the bank movement stays and is reversed on its own date, since it never
        // happened. It is re-keyed from the cheque to itself so the cheque can be realized again when it
        // really is - an event posts only once per key.
        var entry = await _db.GlEntries
            .FirstOrDefaultAsync(e => e.SourceType == GlSources.ChequeRealized && e.SourceId == cheque.Id, cancellationToken)
            .ConfigureAwait(false);
        if (entry is not null)
        {
            entry.SourceType = GlSources.ChequeRealizedUndone;
            entry.SourceId = entry.Id;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (entry is not null)
        {
            await _gl.PostDifferenceAsync(
                new GlPosting(
                    entry.CompanyId, entry.Date, GlSources.ChequeRealizedUndo, entry.Id,
                    $"Cheque {cheque.ChequeNumber} was not realized", []),
                [entry.Id],
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReturnAsync(long chequeId, int expectedRowVersion, CancellationToken cancellationToken = default)
    {
        var cheque = await LoadAsync(chequeId, expectedRowVersion, cancellationToken).ConfigureAwait(false);

        // Realized is allowed: a bank can pay a cheque and take it back days later.
        if (cheque.Status is not (ChequeStatus.Issued or ChequeStatus.Realized))
        {
            throw new ChequeStateException($"This cheque is already {Lower(cheque.Status)}.");
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Voiding the payment is what makes the bill owed again, and it takes the money back from wherever
        // it is: Uncleared Cheques, or Bank.
        switch (cheque.SourceType)
        {
            case ChequeSource.SupplierPayment:
                var supplierPayment = await _db.SupplierPayments
                    .FirstOrDefaultAsync(p => p.Id == cheque.SourceId, cancellationToken)
                    .ConfigureAwait(false);
                if (supplierPayment is not null)
                {
                    await _supplierPayments.VoidAsync(supplierPayment.Id, supplierPayment.RowVersion, cancellationToken).ConfigureAwait(false);
                }

                break;

            case ChequeSource.ExpensePayment:
                var expensePayment = await _db.ExpensePayments
                    .FirstOrDefaultAsync(p => p.Id == cheque.SourceId, cancellationToken)
                    .ConfigureAwait(false);
                if (expensePayment is not null)
                {
                    await _expensePayments.VoidPaymentAsync(expensePayment.Id, expensePayment.RowVersion, cancellationToken).ConfigureAwait(false);
                }

                break;

            case ChequeSource.Expense:
                throw new ChequeStateException(
                    "This cheque was raised with its expense, not as a separate payment. Void the expense instead.");
        }

        cheque.Status = ChequeStatus.Returned;
        cheque.RealizedOn = null;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<Cheque> LoadAsync(long chequeId, int expectedRowVersion, CancellationToken cancellationToken)
    {
        var cheque = await _db.Cheques
            .FirstOrDefaultAsync(c => c.Id == chequeId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ChequeStateException("This cheque came from the old system and cannot be changed here.");

        return cheque.RowVersion == expectedRowVersion
            ? cheque
            : throw new DbUpdateConcurrencyException("This cheque was changed by someone else while you were viewing it.");
    }

#pragma warning disable CA1308 // for a sentence, not for comparison
    private static string Lower(string status) => status.ToLowerInvariant();
#pragma warning restore CA1308
}
