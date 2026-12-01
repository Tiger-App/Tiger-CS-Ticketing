using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.Collections;
using TigerCS.Application.Modules.Collections.Dto;
using TigerCS.Application.Modules.Collections.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Fakes;
using TigerCS.Tests.Notifications.Fakes;

namespace TigerCS.Tests.Collections.Snapshot;

/// <summary>
/// Receivables "By unit" with a custom due-date range (the From Date / To Date filter): the range is inclusive at both ends, Due / Overdue / Total are recomputed over exactly that period
/// (Due and Overdue are still classified against the CURRENT Dubai month: today = 2026-10-14), and the Minimum Total is applied to the recomputed total, never to the unit's full balance.
/// </summary>
public sealed class ReceivablesDateRangeTests
{
    private static readonly DateTime Now = new(2026, 10, 14, 8, 0, 0, DateTimeKind.Utc);
    private static readonly CollectionsCaller Agent = new(Guid.NewGuid(), [Roles.CsAgent], []);

    private static PactInstalmentsAppService Build(params FakeInstalment[] rows)
    {
        var source = new FakeInstalmentSource(Now);
        source.Rows.AddRange(rows);
        var options = new CollectionsOptions { Enabled = true };
        return new PactInstalmentsAppService(options, new PactReceivablesOptions { Enabled = true }, new(options, new FakeDepartmentRepository()), new(options, new FakeTimeProvider(Now)),
            source, NullLogger<PactInstalmentsAppService>.Instance);
    }

    private static FakeInstalment On(string tenant, int unit, DateTime due, decimal remaining, string voucher) =>
        new(4, tenant, "Customer " + tenant, unit, "TP124-" + unit, voucher, due, remaining + 100, 100, remaining, "Installment", true);

    private static Task<CollectionsResult<PactInstalmentsPageDto>> Units(PactInstalmentsAppService service, DateOnly? from, DateOnly? to, decimal? minTotal = null) =>
        service.ListAsync(Agent, null, from, to, "outstanding", null, null, 1, 100, default, "units", null, null, minTotal);

    // Unit 1: Aug 5 (200, Overdue), Sep 5 (300, Overdue), Oct 5 (150, Due), Oct 25 (50, Due: a coming day of the current month). Unit 2: only Aug 20 (400, Overdue).
    private static PactInstalmentsAppService Seed() => Build(
        On("A", 1, new DateTime(2026, 8, 5), 200, "V1"), On("A", 1, new DateTime(2026, 9, 5), 300, "V2"), On("A", 1, new DateTime(2026, 10, 5), 150, "V3"), On("A", 1, new DateTime(2026, 10, 25), 50, "V4"),
        On("B", 2, new DateTime(2026, 8, 20), 400, "V5"));

    private static decimal[] Amounts(PactInstalmentUnitDto unit) =>
        [unit.Instalments.Where(i => i.Classification == "Due").Sum(i => i.RemainingAmount), unit.Instalments.Where(i => i.Classification == "Overdue").Sum(i => i.RemainingAmount), unit.RemainingTotal];

    [Fact]
    public async Task WithoutARange_EveryInstalmentUpToTheEndOfTheCurrentMonthCounts()
    {
        var page = (await Units(Seed(), null, null)).Value!;
        var a = page.Units!.Single(u => u.TenantId == "A");
        Assert.Equal([200m, 500m, 700m], Amounts(a));                           // Due 150+50, Overdue 200+300, Total 700
        Assert.Equal(new DateOnly(2026, 10, 31), page.DateTo);
    }

    [Fact]
    public async Task ARange_RecalculatesDueOverdueAndTotal_OverExactlyThatPeriod()
    {
        var service = Seed();
        var page = (await Units(service, new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 10))).Value!;   // Sep 5 (Overdue 300) + Oct 5 (Due 150); Aug and Oct 25 are outside
        var a = Assert.Single(page.Units!);                                       // unit B has nothing in the period, so it is not listed
        Assert.Equal([150m, 300m, 450m], Amounts(a));
        Assert.Equal(1, page.Totals.UnitCount);
        Assert.Equal(450m, page.Totals.RemainingTotal);
    }

    [Fact]
    public async Task BothEnds_AreInclusive_AndASingleDayRangeWorks()
    {
        var service = Seed();
        var exact = (await Units(service, new DateOnly(2026, 9, 5), new DateOnly(2026, 10, 5))).Value!;    // the first and last day are themselves the due dates
        Assert.Equal([150m, 300m, 450m], Amounts(Assert.Single(exact.Units!)));
        var justInside = (await Units(service, new DateOnly(2026, 9, 6), new DateOnly(2026, 10, 4))).Value!;  // one day tighter on each side: both instalments drop out
        Assert.Empty(justInside.Units!);
        var oneDay = (await Units(service, new DateOnly(2026, 8, 20), new DateOnly(2026, 8, 20))).Value!;
        Assert.Equal([0m, 400m, 400m], Amounts(Assert.Single(oneDay.Units!)));
    }

    [Fact]
    public async Task TheMinimumTotal_IsAppliedToTheRecalculatedTotal_NotTheUnitsFullBalance()
    {
        var service = Seed();
        // Unit A owes 700 in all but only 200 in August: a Minimum Total of 250 must hide it for the August period (strictly greater, on the period's total) yet keep unit B (400).
        var august = (await Units(service, new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31), minTotal: 250m)).Value!;
        Assert.Equal(["B"], august.Units!.Select(u => u.TenantId).ToList());
        var unfiltered = (await Units(service, new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31))).Value!;
        Assert.Equal(2, unfiltered.Units!.Count);
        var whole = (await Units(service, null, null, minTotal: 250m)).Value!;
        Assert.Equal(2, whole.Units!.Count);                                      // over the whole history unit A (700) qualifies again
        var equal = (await Units(service, new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31), minTotal: 400m)).Value!;
        Assert.Empty(equal.Units!);                                               // strictly greater: 400 is not > 400, and A's 200 is not either
    }

    [Fact]
    public async Task ARangeBeyondTheCurrentMonth_NeverReadsTheNextMonthOn()
    {
        var service = Build(On("A", 1, new DateTime(2026, 10, 5), 150, "V1"), On("A", 1, new DateTime(2026, 11, 5), 999, "V2"));
        var page = (await Units(service, new DateOnly(2026, 10, 1), new DateOnly(2027, 3, 31))).Value!;
        Assert.Equal(new DateOnly(2026, 10, 31), page.DateTo);
        Assert.Equal(150m, Assert.Single(page.Units!).RemainingTotal);
    }

    [Fact]
    public async Task AFromDateAfterAToDate_IsRefused_ByTheApiToo()
    {
        var result = await Units(Seed(), new DateOnly(2026, 10, 2), new DateOnly(2026, 10, 1));
        Assert.Equal(CollectionsOutcome.InvalidRequest, result.Outcome);
        Assert.Contains("From date must not be after To date", result.Detail, StringComparison.OrdinalIgnoreCase);
    }
}
