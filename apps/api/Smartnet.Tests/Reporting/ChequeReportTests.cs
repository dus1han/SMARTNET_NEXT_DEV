using FluentAssertions;
using Smartnet.Api.Reporting;
using Smartnet.Domain.Reporting;
using Smartnet.Infrastructure.Entities;

namespace Smartnet.Tests.Reporting;

public sealed class ChequeReportTests
{
    private static Cheque Chq(int id, string amount, string date = "2026-07-15") =>
        new()
        {
            Id = id,
            Amount = amount,
            Chequedate = date,
            Duedate = "2026-08-01",
            Payto = "ABC Traders",
            Bank = "HNB",
            Chkno = "100234",
            Createdby = "Nimal",
            Createddt = "2026-07-15 09:00:00",
            Printeddt = "2026-07-15 09:05:00",
            Company = "1",
            Entry = string.Empty,
            Supcode = string.Empty,
        };

    [Fact]
    public void It_totals_and_derives_amount_in_words()
    {
        var report = ChequeReport.Build([Chq(1, "1250")], ReportPeriod.All);

        report.Total.Should().Be(1250m);
        report.Count.Should().Be(1);
        report.Rows[0].AmountInWords.Should().Be("ONE THOUSAND TWO HUNDRED FIFTY ONLY");
        report.Rows[0].HasDataIssue.Should().BeFalse();
    }

    [Fact]
    public void The_created_and_printed_fields_are_each_their_own_value()
    {
        // The legacy export collapsed these three into one cell; here they are distinct.
        var row = ChequeReport.Build([Chq(1, "10")], ReportPeriod.All).Rows[0];

        row.CreatedBy.Should().Be("Nimal");
        row.CreatedAt.Should().Be("2026-07-15 09:00:00");
        row.PrintedAt.Should().Be("2026-07-15 09:05:00");
    }

    [Fact]
    public void A_non_numeric_amount_is_flagged_and_never_thrown()
    {
        var report = ChequeReport.Build([Chq(1, "n/a")], ReportPeriod.All);

        report.Rows[0].Amount.Should().Be(0m);
        report.Rows[0].HasDataIssue.Should().BeTrue();
        report.FlaggedCount.Should().Be(1);
    }

    [Fact]
    public void It_filters_by_cheque_date()
    {
        var cheques = new[] { Chq(1, "10", "2026-07-10"), Chq(2, "10", "2026-08-10") };
        var july = new ReportPeriod(new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31));

        ChequeReport.Build(cheques, july).Count.Should().Be(1);
    }

    private static readonly DateOnly Today = new(2026, 8, 15);

    private static Cheque[] Mixed()
    {
        var realized = Chq(1, "1");
        realized.Status = "Realized";
        realized.RealizedOn = new DateOnly(2026, 8, 3); // written in July, paid in August
        var assumed = Chq(2, "2");                      // realized before tracking began: no date, due 1 August
        assumed.Status = "Realized";
        var future = Chq(3, "4");
        future.Duedate = "2026-08-16";
        var due = Chq(4, "8");
        due.Duedate = "2026-08-15";
        var returned = Chq(5, "16");
        returned.Status = "Returned";
        var voided = Chq(6, "32");
        voided.DeletedAt = new DateTime(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc);
        return [realized, assumed, future, due, returned, voided];
    }

    [Theory]
    [InlineData(null, 31)] // everything but the voided one
    [InlineData("realized", 3)]
    [InlineData("future", 4)]
    [InlineData("due", 8)]
    [InlineData("returned", 16)]
    public void Each_filter_shows_its_own_cheques_and_never_a_voided_one(string? filter, int total) =>
        ChequeReport.Build(Mixed(), ReportPeriod.All, filter, Today).Total.Should().Be(total);

    [Fact]
    public void Realized_cheques_are_those_the_bank_paid_in_the_period()
    {
        ChequeReport.Build(Mixed(), new ReportPeriod(new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31)), "realized", Today)
            .Count.Should().Be(0, "both were written in July but paid in August");
        ChequeReport.Build(Mixed(), new ReportPeriod(new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31)), "realized", Today)
            .Count.Should().Be(2);
    }

    [Fact]
    public void Future_cheques_are_shown_whatever_the_period()
    {
        var september = new ReportPeriod(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30));

        ChequeReport.Build(Mixed(), september, "future", Today).Count.Should().Be(1);
    }

    [Fact]
    public void The_totals_split_realized_future_and_due()
    {
        var report = ChequeReport.Build(Mixed(), ReportPeriod.All, null, Today);

        (report.RealizedTotal, report.FutureTotal, report.DueTotal).Should().Be((3m, 4m, 8m));
    }
}
