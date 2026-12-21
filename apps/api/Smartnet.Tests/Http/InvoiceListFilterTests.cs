using System.Globalization;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Smartnet.Domain.MasterData;
using Smartnet.Infrastructure.Persistence;

namespace Smartnet.Tests.Http;

/// <summary>
/// The invoice list's column filters, over HTTP against MySQL — so the SQL half (dates as text, codes,
/// types) is proven to translate, and the in-memory half (status, total) to agree with what the list shows.
/// </summary>
[Collection(nameof(ApiCollection))]
public sealed class InvoiceListFilterTests
{
    private readonly ApiFixture _api;

    public InvoiceListFilterTests(ApiFixture api) => _api = api;

    private sealed record Row(string Number, string Type, decimal Total, decimal Outstanding);

    private sealed record Page(List<Row> Rows, int Total);

    [Fact]
    public async Task Filters_on_several_columns_apply_together()
    {
        var (code, n) = await SeedAsync();

        // One customer alone: every live invoice of theirs, the deleted one excluded.
        (await ListAsync($"customer={code}")).Should().BeEquivalentTo([n("A"), n("B"), n("C"), n("D")]);

        // Customer AND date range.
        (await ListAsync($"customer={code}&dateFrom=2024-02-01&dateTo=2024-03-31"))
            .Should().BeEquivalentTo([n("B"), n("C")]);

        // Customer AND type.
        (await ListAsync($"customer={code}&type=CASH")).Should().BeEquivalentTo([n("C")]);

        // Customer AND status — two statuses are alternatives.
        (await ListAsync($"customer={code}&status=paid")).Should().BeEquivalentTo([n("C")]);
        (await ListAsync($"customer={code}&status=unpaid")).Should().BeEquivalentTo([n("A"), n("B"), n("D")]);
        (await ListAsync($"customer={code}&status=paid&status=overdue90")).Should().BeEquivalentTo([n("A"), n("B"), n("C"), n("D")]);

        // Customer AND total range AND status AND date.
        (await ListAsync($"customer={code}&minTotal=150&maxTotal=400&status=unpaid&dateFrom=2024-02-01"))
            .Should().BeEquivalentTo([n("B")]);
    }

    [Fact]
    public async Task The_types_endpoint_lists_the_types_in_use()
    {
        await SeedAsync();

        var types = await _api.SignedIn.GetFromJsonAsync<List<string>>("/api/invoices/types");

        types.Should().Contain(["CASH", "CREDIT"]).And.OnlyHaveUniqueItems();
    }

    private async Task<List<string>> ListAsync(string query)
    {
        var response = await _api.SignedIn.GetAsync($"/api/invoices?pageSize=200&{query}");
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        var page = await response.Content.ReadFromJsonAsync<Page>();
        page!.Total.Should().Be(page.Rows.Count);
        return page.Rows.Select(r => r.Number).ToList();
    }

    /// <summary>
    /// Four live legacy invoices for one fresh customer, and a fifth that has been voided:
    /// A 2024-01-10 CREDIT 100 unpaid · B 2024-02-15 CREDIT 300 unpaid · C 2024-03-20 CASH 200 paid ·
    /// D 2024-04-25 CREDIT 500 unpaid · E (deleted) 2024-02-20 CREDIT 250 unpaid.
    /// </summary>
    private async Task<(string Code, Func<string, string> Number)> SeedAsync()
    {
        await using var db = new SmartnetDbContext(
            new DbContextOptionsBuilder<SmartnetDbContext>()
                .UseMySql(_api.ConnectionString, SmartnetServerVersion.Value,
                    mysql => mysql.MigrationsAssembly(typeof(SmartnetDbContext).Assembly.FullName))
                .Options);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var customer = new Customer { Code = $"CF-{suffix}", Name = "Filter Co" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var company = _api.CompanyId.ToString(CultureInfo.InvariantCulture);
        string Number(string letter) => $"SNF-{letter}{suffix}";

        async Task Insert(string letter, string date, string type, string total, string balance, bool deleted = false)
        {
            var number = Number(letter);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO invoice_h
                  (it, invoiceno, invtype, indate, customer, totamount, balance, preparedby, cdatetime, cost,
                   company, novattotal, vtype, vper, discountper, beforedisctot, contactperson, company_id, data_origin)
                VALUES
                  ('SERVICE', {number}, {type}, {date}, {customer.Code}, {total}, {balance}, 'Old User',
                   '2024-01-01 10:00:00', '0', {company}, {total}, '0', '0', '0', {total}, 'Mr F', {_api.CompanyId}, 'legacy')
                """);

            if (deleted)
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE invoice_h SET deleted_at = UTC_TIMESTAMP() WHERE invoiceno = {number}");
            }
        }

        await Insert("A", "2024-01-10", "CREDIT", "100", "100");
        await Insert("B", "2024-02-15", "CREDIT", "300", "300");
        await Insert("C", "2024-03-20", "CASH", "200", "0");
        await Insert("D", "2024-04-25", "CREDIT", "500", "500");
        await Insert("E", "2024-02-20", "CREDIT", "250", "250", deleted: true);

        return (customer.Code, Number);
    }
}
