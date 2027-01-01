using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Smartnet.Domain.Documents;
using Smartnet.Domain.Ledger;
using Smartnet.Domain.MasterData;
using Smartnet.Domain.Settings;
using Smartnet.Infrastructure.Documents;
using Smartnet.Infrastructure.Ledger;
using Smartnet.Infrastructure.Persistence;
using Smartnet.Tests.Auditing;

namespace Smartnet.Tests.Documents;

/// <summary>
/// An issued cheque and the bank: the money waits in Uncleared Cheques until the bank pays it, and comes
/// back from wherever it is when the cheque is returned.
/// </summary>
[Collection(nameof(AuditCollection))]
public sealed class ChequeRealizationTests
{
    private static readonly TimeProvider Clock = TimeProvider.System;
    private static readonly DateOnly Written = new(2026, 7, 17);
    private static readonly DateOnly Paid = new(2026, 8, 3);

    private readonly AuditFixture _fixture;

    public ChequeRealizationTests(AuditFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task A_cheque_leaves_the_bank_when_it_is_realized_not_when_it_is_written()
    {
        var s = await PaySupplierByCheque(100m);
        (await Balances(s)).Should().Be(new Ledger(Uncleared: -100m, Bank: 0m, Payable: 100m));

        await Realize(s);

        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: -100m, Payable: 100m));
        var cheque = await Cheque(s);
        cheque.Status.Should().Be(ChequeStatus.Realized);
        cheque.RealizedOn.Should().Be(Paid);

        await using var db = _fixture.CreateContext(s.Change);
        (await db.GlEntries.SingleAsync(e => e.SourceType == GlSources.ChequeRealized && e.SourceId == s.ChequeId))
            .Date.Should().Be(Paid);
    }

    [Fact]
    public async Task A_realized_cheque_can_be_undone_and_realized_again()
    {
        var s = await PaySupplierByCheque(100m);
        await Realize(s);

        await With(s, (r, v) => r.UndoRealizeAsync(s.ChequeId, v));
        (await Balances(s)).Should().Be(new Ledger(Uncleared: -100m, Bank: 0m, Payable: 100m));
        (await Cheque(s)).RealizedOn.Should().BeNull();

        // More than once: each mistake is its own pair of entries, and the last realization still returns cleanly.
        await Realize(s);
        await With(s, (r, v) => r.UndoRealizeAsync(s.ChequeId, v));
        await Realize(s);
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: -100m, Payable: 100m));

        await With(s, (r, v) => r.ReturnAsync(s.ChequeId, v));
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: 0m, Payable: 0m));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the bank paid it, then took it back
    public async Task A_returned_cheque_makes_the_bill_owed_again(bool realizedFirst)
    {
        var s = await PaySupplierByCheque(100m);
        if (realizedFirst)
        {
            await Realize(s);
        }

        await With(s, (r, v) => r.ReturnAsync(s.ChequeId, v));

        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: 0m, Payable: 0m));
        (await Cheque(s)).Status.Should().Be(ChequeStatus.Returned);

        await using var db = _fixture.CreateContext(s.Change);
        (await db.PayablesLedger.Where(e => e.SupplierInvoiceId == s.InvoiceId).SumAsync(e => e.Amount)).Should().Be(100m);
        (await db.SupplierPayments.AnyAsync(p => p.Id == s.PaymentId)).Should().BeFalse();
    }

    [Fact]
    public async Task Voiding_the_payment_cancels_its_cheque()
    {
        var s = await PaySupplierByCheque(100m);

        await using (var db = _fixture.CreateContext(s.Change))
        {
            var version = await db.SupplierPayments.Where(p => p.Id == s.PaymentId).Select(p => p.RowVersion).SingleAsync();
            await SupplierPayments(db, s.Change).VoidAsync(s.PaymentId, version);
        }

        (await Cheque(s)).Status.Should().Be(ChequeStatus.Cancelled);
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: 0m, Payable: 0m));

        var realize = () => Realize(s);
        await realize.Should().ThrowAsync<ChequeStateException>();
    }

    [Fact]
    public async Task A_payment_from_before_this_existed_is_not_taken_out_of_the_bank_twice()
    {
        var s = await PaySupplierByCheque(100m);

        // What such a payment looks like: its entry credited Bank outright.
        await using (var db = _fixture.CreateContext(s.Change))
        {
            var bank = new GlAccount
            {
                CompanyId = s.CompanyId, Code = GlAccountCodes.Bank, Name = "Bank", Type = AccountType.Asset, IsCashOrBank = true,
            };
            db.GlAccounts.Add(bank);
            await db.SaveChangesAsync();

            var line = await db.GlLines.SingleAsync(l =>
                db.GlEntries.Any(e => e.Id == l.GlEntryId && e.SourceType == GlSources.SupplierPayment && e.SourceId == s.PaymentId)
                && l.Credit > 0m);
            line.AccountId = bank.Id;
            await db.SaveChangesAsync();
        }

        await Realize(s);
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: -100m, Payable: 100m));

        await With(s, (r, v) => r.ReturnAsync(s.ChequeId, v));
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: 0m, Payable: 0m));
    }

    [Fact]
    public async Task An_expense_paid_by_cheque_is_realized_and_returned_the_same_way()
    {
        var companyId = (await SeedCompany()).Id;
        var change = new FakeChangeContext { UserId = 1, CompanyId = companyId };
        Setup s;

        await using (var db = _fixture.CreateContext(change))
        {
            var category = new ExpenseCategory { Name = $"Rent-{Guid.NewGuid():N}"[..12] };
            db.ExpenseCategories.Add(category);
            await db.SaveChangesAsync();

            var expenseId = (await new ExpenseService(db, new GeneralLedger(db), change, Clock).CreateAsync(new NewExpense(
                companyId, category.Id, Written, null, "Office rent", 90m, 0m, null, 90m))).Id;
            var paymentId = (await ExpensePayments(db, change).RecordPaymentAsync(expenseId, new RecordExpensePayment(
                90m, Written, "Cheque", "100234", ChequePayee: "Landlord", ChequeBank: "NTB", ChequeNumber: "100234",
                ChequeDueDate: Paid))).PaymentId;
            var chequeId = await db.Cheques
                .Where(c => c.SourceType == ChequeSource.ExpensePayment && c.SourceId == paymentId)
                .Select(c => c.Id)
                .SingleAsync();
            s = new Setup(companyId, 0, paymentId, chequeId, change);
        }

        // The payable nets to zero: owed by the expense, settled by the payment.
        (await Balances(s)).Should().Be(new Ledger(Uncleared: -90m, Bank: 0m, Payable: 0m));
        await Realize(s);
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: -90m, Payable: 0m));
        await With(s, (r, v) => r.ReturnAsync(s.ChequeId, v));
        (await Balances(s)).Should().Be(new Ledger(Uncleared: 0m, Bank: 0m, Payable: -90m));
    }

    [Fact]
    public async Task A_cheque_is_not_realized_in_the_future_or_from_a_stale_copy_or_twice()
    {
        var s = await PaySupplierByCheque(100m);

        var future = () => With(s, (r, v) => r.RealizeAsync(s.ChequeId, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(5), v));
        await future.Should().ThrowAsync<ChequeStateException>();

        var stale = () => With(s, (r, v) => r.RealizeAsync(s.ChequeId, Paid, v + 1));
        await stale.Should().ThrowAsync<DbUpdateConcurrencyException>();

        await Realize(s);
        var twice = () => Realize(s);
        await twice.Should().ThrowAsync<ChequeStateException>();
    }

    [Fact]
    public async Task A_cheque_its_payment_is_waiting_on_cannot_be_voided_by_itself()
    {
        var s = await PaySupplierByCheque(100m);

        async Task VoidCheque()
        {
            var version = (await Cheque(s)).RowVersion;
            await using var db = _fixture.CreateContext(s.Change);
            await new ChequeService(db, s.Change, Clock).VoidAsync(s.ChequeId, version);
        }

        await FluentActions.Awaiting(VoidCheque).Should().ThrowAsync<ChequeStateException>();
        await Realize(s);
        await FluentActions.Awaiting(VoidCheque).Should().ThrowAsync<ChequeStateException>();
    }

    // --- Helpers ---------------------------------------------------------------------------------

    private sealed record Setup(long CompanyId, long InvoiceId, long PaymentId, long ChequeId, FakeChangeContext Change);

    private sealed record Ledger(decimal Uncleared, decimal Bank, decimal Payable);

    private static SupplierPaymentService SupplierPayments(SmartnetDbContext db, FakeChangeContext change) =>
        new(db, new ChequeService(db, change, Clock), new GeneralLedger(db), change, Clock);

    private static ExpensePaymentService ExpensePayments(SmartnetDbContext db, FakeChangeContext change) =>
        new(db, new ChequeService(db, change, Clock), new GeneralLedger(db), change, Clock);

    private async Task With(Setup s, Func<ChequeRealizer, int, Task> act)
    {
        var version = (await Cheque(s)).RowVersion;
        await using var db = _fixture.CreateContext(s.Change);
        await act(
            new ChequeRealizer(db, SupplierPayments(db, s.Change), ExpensePayments(db, s.Change), new GeneralLedger(db), Clock),
            version);
    }

    private Task Realize(Setup s) => With(s, (r, v) => r.RealizeAsync(s.ChequeId, Paid, v));

    private async Task<Cheque> Cheque(Setup s)
    {
        await using var db = _fixture.CreateContext(s.Change);
        return await db.Cheques.AsNoTracking().SingleAsync(c => c.Id == s.ChequeId);
    }

    /// <summary>Debit less credit on each account, across everything the company has posted.</summary>
    private async Task<Ledger> Balances(Setup s)
    {
        await using var db = _fixture.CreateContext(s.Change);

        async Task<decimal> Of(string code) =>
            await db.GlLines
                .Where(l => db.GlAccounts.Any(a => a.Id == l.AccountId && a.CompanyId == s.CompanyId && a.Code == code))
                .SumAsync(l => l.Debit - l.Credit);

        return new Ledger(await Of(GlAccountCodes.UnclearedCheques), await Of(GlAccountCodes.Bank), await Of(GlAccountCodes.AccountsPayable));
    }

    private async Task<Company> SeedCompany()
    {
        await using var db = _fixture.CreateContext(new FakeChangeContext { UserId = 1 });
        var company = new Company { Name = "Smart Net (test)", VatCode = "1", IsVatRegistered = true };
        db.Companies.Add(company);
        await db.SaveChangesAsync();
        return company;
    }

    private async Task<Setup> PaySupplierByCheque(decimal amount)
    {
        var companyId = (await SeedCompany()).Id;
        var change = new FakeChangeContext { UserId = 1, CompanyId = companyId };
        await using var db = _fixture.CreateContext(change);

        var supplier = new Supplier { Code = $"S-{Guid.NewGuid():N}"[..12], Name = "Widgets Ltd" };
        db.Suppliers.Add(supplier);
        await db.SaveChangesAsync();

        var number = $"SI-{Guid.NewGuid():N}"[..14];
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO `supplier_invoice` (`invno`, `supcode`, `amount`, `paymentstat`, `invdate`, `company`, `data_origin`)
            VALUES ({number}, {supplier.Code}, {amount}, 'Pending', '2026-07-01', {companyId}, 'legacy')
            """);
        var invoiceId = await db.Database
            .SqlQuery<long>($"SELECT id AS Value FROM supplier_invoice WHERE invno = {number}")
            .SingleAsync();
        db.PayablesLedger.Add(new PayablesLedgerEntry
        {
            SupplierId = supplier.Id,
            SupplierInvoiceId = invoiceId,
            Type = PayablesLedgerEntryType.OpeningBalance,
            Amount = amount,
            OccurredAt = new DateTime(2026, 7, 1),
        });
        await db.SaveChangesAsync();

        var paymentId = (await SupplierPayments(db, change).CreateAsync(new NewSupplierPayment(
            companyId, supplier.Id, Written, "Cheque", "600321", Guid.NewGuid().ToString("N"),
            [new NewSupplierPaymentAllocation(invoiceId, amount)],
            ChequeBank: "NTB", ChequeNumber: "600321", ChequeDate: Written, ChequeDueDate: Paid))).Id;

        var chequeId = await db.Cheques
            .Where(c => c.SourceType == ChequeSource.SupplierPayment && c.SourceId == paymentId)
            .Select(c => c.Id)
            .SingleAsync();
        return new Setup(companyId, invoiceId, paymentId, chequeId, change);
    }
}
