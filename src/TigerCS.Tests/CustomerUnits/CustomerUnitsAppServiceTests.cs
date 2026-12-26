using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.Collections;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.Collections.Services;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Tests.Collections.Crm;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>
/// Customer Units: which CRM sale relations appear (Sold / Contract only - CRM Sold = 8, Contract = 9, shown under their CRM names), one row per customer-unit relationship, the combined filters,
/// server-side paging of 50, and the honest states when the CRM snapshot is off, not loaded, stale, failed or unreadable. The rows go through the REAL refresh service, so the
/// eligibility rule is the production one.
/// </summary>
public sealed class CustomerUnitsAppServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(Now); }

    private static async Task<(CustomerUnitsAppService Service, FakeCustomerUnitStore Store)> ArrangeAsync(
        IEnumerable<CrmUnitOwnerDto> owners, bool enabled = true, int maxAgeMinutes = 360)
    {
        var options = new CollectionsCrmOwnersOptions { Enabled = true, MaxAgeMinutes = maxAgeMinutes };
        var gateway = new FakeCrmUnitOwnersGateway();
        gateway.Owners.AddRange(owners);
        var store = new FakeCustomerUnitStore();
        var refresh = await new CollectionsCrmOwnersRefreshService(options, gateway, store, NullLogger<CollectionsCrmOwnersRefreshService>.Instance).RefreshAsync(default);
        Assert.True(refresh.Succeeded || gateway.Owners.Count == 0, refresh.Message);
        options.Enabled = enabled;
        return (new CustomerUnitsAppService(store, options, new Clock()), store);
    }

    private static CrmUnitOwnerDto Owner(int customer, string project, string unit, int status = 8, string? statusName = "Sold", string? name = null, string? mobile = "0501234567",
        int customerType = 1, int leadId = 0, int? projectId = null, string projectName = "Project") =>
        FakeCrmUnitOwnersGateway.Owner(customer, project, unit, name ?? $"Customer {customer}", mobile, leadStatus: status, statusName: statusName, customerType: customerType, leadId: leadId)
            with { ProjectId = projectId ?? int.Parse(project[2..]), ProjectName = projectName, UnitId = customer * 1000 + (int.TryParse(unit, out var unitNo) ? unitNo : 1) };

    private static CrmUnitOwnerDto[] Mixed() =>
    [
        Owner(1, "TP140", "101", 8, "Sold", "Sold Buyer", "0501111111", projectName: "Al Ghaf"),
        Owner(2, "TP140", "102", 9, "Contract", "Contract Buyer", "0502222222", projectName: "Al Ghaf"),
        Owner(3, "TP124", "201", 6, "Cancelled", "Cancelled Buyer", "0503333333"),            // Cancelled: never
        Owner(4, "TP124", "202", 4, "Approved", "Approved Buyer", "0504444444"),              // Approved is not a sale
        Owner(5, "TP124", "203", 2, "Reserved", "Reserved Buyer", "0505555555"),              // any other status: never
        Owner(6, "TP124", "204", 8, "Sold", "A Tenant", "0506666666", customerType: 2),       // not a buyer: never
        Owner(7, "TP124", "205", 8, "Sold", "No Ticket Ever", "+971 55 777 7777", projectName: "Blue Wave"),
    ];

    [Fact]
    public async Task The_email_is_the_full_address_CRM_sent_for_the_same_customer_and_a_missing_one_is_null()
    {
        var (service, _) = await ArrangeAsync(
        [
            Owner(1, "TP116", "101", projectId: 116, projectName: "Guzel Towers") with { Email = " Sara.Ahmed+units@Example-Mail.co.ae " },
            Owner(1, "TP116", "102", projectId: 116, projectName: "Guzel Towers") with { Email = "Sara.Ahmed+units@Example-Mail.co.ae" },
            Owner(2, "TP116", "103", projectId: 116, projectName: "Guzel Towers") with { Email = "omar@example.test" },
            Owner(3, "TP116", "104", projectId: 116, projectName: "Guzel Towers") with { Email = null },
            Owner(4, "TP116", "105", projectId: 116, projectName: "Guzel Towers") with { Email = "   " },
        ]);
        var items = (await service.ListAsync(new(ProjectId: 116))).Items;

        Assert.Equal(["Sara.Ahmed+units@Example-Mail.co.ae", "Sara.Ahmed+units@Example-Mail.co.ae"], items.Where(i => i.CrmCustomerId == 1).Select(i => i.Email));
        Assert.Equal("omar@example.test", items.Single(i => i.CrmCustomerId == 2).Email);   // never another customer's address
        Assert.Null(items.Single(i => i.CrmCustomerId == 3).Email);
        Assert.Null(items.Single(i => i.CrmCustomerId == 4).Email);
    }

    [Fact]
    public async Task The_email_does_not_change_the_filters_paging_or_eligibility()
    {
        var (service, _) = await ArrangeAsync(Mixed());
        var all = await service.ListAsync(new());
        var byUnit = await service.ListAsync(new(Unit: "102"));

        Assert.Equal(3, all.TotalCount);                                    // still Sold / Contract only
        Assert.Equal(["Contract Buyer"], byUnit.Items.Select(i => i.CustomerName));
        Assert.All(all.Items, i => Assert.Equal("crm@example.test", i.Email));
    }

    [Fact]
    public async Task The_list_is_ordered_by_project_id_descending()
    {
        var (service, _) = await ArrangeAsync(Mixed());
        var result = await service.ListAsync(new());

        Assert.Equal([140, 140, 124], result.Items.Select(i => i.ProjectId));   // 140 (Al Ghaf) before 124 (Blue Wave): the id, not the name, decides
    }

    [Fact]
    public async Task Only_Contract_and_Sold_buyers_are_listed_and_nothing_else()
    {
        var (service, _) = await ArrangeAsync(Mixed());
        var result = await service.ListAsync(new());

        Assert.Equal(["Contract Buyer", "No Ticket Ever", "Sold Buyer"], result.Items.Select(i => i.CustomerName).Order());
        Assert.Equal("Sold", result.Items.Single(i => i.CustomerName == "Sold Buyer").Status);
        Assert.Equal("Contract", result.Items.Single(i => i.CustomerName == "Contract Buyer").Status);
        Assert.All(result.Items, i => Assert.Contains(i.Status, new[] { "Contract", "Sold" }));
        Assert.Equal(3, result.TotalCount);
        Assert.Equal("Ready", result.Data.Status);
    }

    [Fact]
    public async Task A_customer_with_no_ticket_is_listed_and_the_row_carries_the_existing_directory_key()
    {
        var (service, _) = await ArrangeAsync(Mixed());
        var row = (await service.ListAsync(new())).Items.Single(i => i.CrmCustomerId == 7);

        Assert.Equal("crm:7", row.CustomerKey);
        Assert.Equal("+971557777777", row.PhoneNumber);
        Assert.Equal("Blue Wave", row.ProjectName);
        Assert.Equal("205", row.UnitNumber);
        Assert.Equal("TP124-205", row.UnitCode);
    }

    [Fact]
    public async Task A_customer_with_several_units_has_one_row_per_unit_with_the_same_customer_key()
    {
        var (service, _) = await ArrangeAsync(
        [
            Owner(9, "TP140", "101", 8, "Sold", "Many Units", "0509999999") with { UnitId = 11 },
            Owner(9, "TP140", "102", 9, "Contract", "Many Units", "0509999999") with { UnitId = 12, LeadId = 92 },
            Owner(9, "TP124", "301", 8, "Sold", "Many Units", "0509999999") with { UnitId = 13, LeadId = 93 },
        ]);
        var result = await service.ListAsync(new());

        Assert.Equal(3, result.Items.Count);
        Assert.All(result.Items, i => Assert.Equal("crm:9", i.CustomerKey));
        Assert.Equal(["TP124-301", "TP140-101", "TP140-102"], result.Items.Select(i => i.UnitCode).Order());
        Assert.Equal(2, result.Items.Count(i => i.Status == "Sold"));
    }

    [Fact]
    public async Task One_customer_holding_a_Sold_and_a_Contract_lead_of_the_same_unit_is_one_Sold_row()
    {
        var (service, _) = await ArrangeAsync(
        [
            Owner(9, "TP140", "101", 9, "Contract", "Both", leadId: 1) with { UnitId = 11 },
            Owner(9, "TP140", "101", 8, "Sold", "Both", leadId: 2) with { UnitId = 11 },
        ]);
        var result = await service.ListAsync(new());

        var row = Assert.Single(result.Items);
        Assert.Equal("Sold", row.Status);
    }

    [Fact]
    public async Task The_filters_combine_with_AND()
    {
        var (service, _) = await ArrangeAsync(Mixed());

        Assert.Equal(["Contract Buyer", "Sold Buyer"], (await service.ListAsync(new(ProjectId: 140))).Items.Select(i => i.CustomerName).Order());
        Assert.Equal(["Contract Buyer"], (await service.ListAsync(new(ProjectId: 140, Status: "Contract"))).Items.Select(i => i.CustomerName));
        Assert.Empty((await service.ListAsync(new(ProjectId: 124, Status: "Contract"))).Items);
        Assert.Equal(["Sold Buyer"], (await service.ListAsync(new(Unit: "101", Status: "Sold"))).Items.Select(i => i.CustomerName));
        Assert.Empty((await service.ListAsync(new(Unit: "101", Status: "Contract"))).Items);
        Assert.Equal(["Sold Buyer"], (await service.ListAsync(new(ProjectId: 140, Unit: "TP140-101", Phone: "050 111 1111", Status: "All"))).Items.Select(i => i.CustomerName));
        Assert.Equal(3, (await service.ListAsync(new(Status: "all"))).TotalCount);
        Assert.Equal(3, (await service.ListAsync(new(Status: "nonsense"))).TotalCount);   // an unknown status is "All", never a crash
    }

    [Theory]
    [InlineData("TP140-101")]
    [InlineData("tp140-101")]
    [InlineData(" 140-101 ")]
    [InlineData("101")]
    public async Task The_unit_filter_matches_a_unit_number_or_a_unit_code_in_any_written_form(string unit)
    {
        var (service, _) = await ArrangeAsync(Mixed());
        Assert.Equal(["Sold Buyer"], (await service.ListAsync(new(Unit: unit))).Items.Select(i => i.CustomerName));
    }

    [Theory]
    [InlineData("+971501111111")]
    [InlineData("+971 50 111 1111")]
    [InlineData("00971501111111")]
    [InlineData("971501111111")]
    [InlineData("0501111111")]
    [InlineData("050 111 1111")]
    [InlineData("(050) 111-1111")]
    public async Task The_phone_filter_reads_international_and_local_forms_as_the_same_number(string phone)
    {
        var (service, _) = await ArrangeAsync(Mixed());
        Assert.Equal(["Sold Buyer"], (await service.ListAsync(new(Phone: phone))).Items.Select(i => i.CustomerName));
    }

    [Fact]
    public async Task A_partial_phone_matches_by_digits_and_a_phone_with_no_digits_matches_nobody()
    {
        var (service, _) = await ArrangeAsync(Mixed());
        Assert.Equal(["Contract Buyer"], (await service.ListAsync(new(Phone: "22222"))).Items.Select(i => i.CustomerName));
        Assert.Empty((await service.ListAsync(new(Phone: "abc"))).Items);
        Assert.Empty((await service.ListAsync(new(Phone: "05"))).Items);   // too short to be a number: matches nothing rather than everything
    }

    // ---- partial (contains) search ----

    private static CrmUnitOwnerDto[] Search210() =>
    [
        Owner(1, "TP140", "210-A", name: "Alpha", mobile: "0501110001", projectName: "Al Ghaf"),
        Owner(2, "TP140", "210-B", name: "Bravo", mobile: "0501110002", projectName: "Al Ghaf"),
        Owner(3, "TP140", "2101", status: 9, statusName: "Contract", name: "Charlie", mobile: "0502220003", projectName: "Al Ghaf"),
        Owner(4, "TP124", "1210", name: "Delta", mobile: "0503330004", projectName: "Blue Wave"),
        Owner(5, "TP124", "310", name: "Echo", mobile: "0504440005", projectName: "Blue Wave"),
        Owner(6, "TP124", "220", name: "Foxtrot", mobile: "0505550006", projectName: "Blue Wave"),
        Owner(7, "TP140", "210-C", status: 6, statusName: "Cancelled", name: "Golf", mobile: "0506660007", projectName: "Al Ghaf"),   // Cancelled: never listed, however well it matches
        Owner(8, "TP140", "210-D", status: 4, statusName: "Approved", name: "Hotel", mobile: "0507770008", projectName: "Al Ghaf"),    // Approved: never listed
    ];

    [Fact]
    public async Task Searching_210_returns_every_unit_that_contains_it_in_the_number_and_never_one_that_does_not()
    {
        var (service, _) = await ArrangeAsync(Search210());
        var result = await service.ListAsync(new(Unit: "210"));

        Assert.Equal(["1210", "210-A", "210-B", "2101"], result.Items.Select(i => i.UnitNumber).Order(StringComparer.Ordinal));   // 310 and 220 do not contain "210"
    }

    [Fact]
    public async Task The_unit_search_also_matches_inside_the_unit_code()
    {
        var (service, _) = await ArrangeAsync(Search210());

        Assert.Equal(["Alpha", "Bravo", "Charlie"], (await service.ListAsync(new(Unit: "TP140-210"))).Items.Select(i => i.CustomerName).Order(StringComparer.Ordinal));
        Assert.Equal(3, (await service.ListAsync(new(Unit: "P140"))).TotalCount);   // the middle of a code: the three eligible TP140 units
    }

    [Theory]
    [InlineData("210")]
    [InlineData("  210  ")]
    [InlineData("\t210\n")]
    public async Task The_unit_search_trims_the_input(string term)
    {
        var (service, _) = await ArrangeAsync(Search210());
        Assert.Equal(4, (await service.ListAsync(new(Unit: term))).TotalCount);
    }

    [Theory]
    [InlineData("210-a")]
    [InlineData("210-A")]
    [InlineData("tp140-210-a")]
    [InlineData("  Tp140-210-A ")]
    public async Task The_unit_search_ignores_case(string term)
    {
        var (service, _) = await ArrangeAsync(Search210());
        Assert.Equal(["Alpha"], (await service.ListAsync(new(Unit: term))).Items.Select(i => i.CustomerName));
    }

    [Fact]
    public async Task A_blank_unit_search_is_no_filter_and_only_Sold_and_Contract_are_ever_listed()
    {
        var (service, _) = await ArrangeAsync(Search210());

        Assert.Equal(6, (await service.ListAsync(new(Unit: "   "))).TotalCount);   // 8 relations - the Cancelled and the Approved one
        Assert.DoesNotContain(("Golf"), (await service.ListAsync(new())).Items.Select(i => i.CustomerName));
        Assert.DoesNotContain("Hotel", (await service.ListAsync(new(Unit: "210"))).Items.Select(i => i.CustomerName));
    }

    [Fact]
    public async Task The_partial_unit_search_keeps_the_selected_project_and_status()
    {
        var (service, _) = await ArrangeAsync(Search210());

        Assert.Equal(["1210"], (await service.ListAsync(new(Unit: "210", ProjectId: 124))).Items.Select(i => i.UnitNumber));
        Assert.Equal(["2101"], (await service.ListAsync(new(Unit: "210", Status: "Contract"))).Items.Select(i => i.UnitNumber));
        Assert.Equal(["210-A", "210-B"], (await service.ListAsync(new(Unit: "210", ProjectId: 140, Status: "Sold"))).Items.Select(i => i.UnitNumber).Order(StringComparer.Ordinal));
        Assert.Empty((await service.ListAsync(new(Unit: "210", ProjectId: 124, Status: "Contract"))).Items);
    }

    [Theory]
    [InlineData("050 111")]
    [InlineData("50111")]
    [InlineData("0501110")]
    [InlineData("+97150111")]
    [InlineData("00971 50 111")]
    [InlineData("(050) 111")]
    public async Task A_partial_phone_in_any_written_form_finds_the_numbers_that_contain_it(string phone)
    {
        var (service, _) = await ArrangeAsync(Search210());
        Assert.Equal(["Alpha", "Bravo"], (await service.ListAsync(new(Phone: phone))).Items.Select(i => i.CustomerName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("1110002", "Bravo")]       // the middle of a number
    [InlineData("0112", "")]               // 4 digits that are in no number
    public async Task A_partial_phone_matches_anywhere_in_the_normalised_number(string phone, string expected)
    {
        var (service, _) = await ArrangeAsync(Search210());
        Assert.Equal(expected.Length == 0 ? [] : new[] { expected }, (await service.ListAsync(new(Phone: phone))).Items.Select(i => i.CustomerName));
    }

    [Fact]
    public async Task Unit_phone_project_and_status_combine_and_the_filter_is_applied_before_paging()
    {
        // 120 Contract + 120 Sold units "5NN" in project 140, 30 more in project 124: the filter decides what is counted and paged.
        var owners = Enumerable.Range(1, 120).Select(i => Owner(i, "TP140", $"5{i:000}", status: 9, statusName: "Contract", name: $"C{i:000}", mobile: $"05011{i:00000}", projectName: "Al Ghaf"))
            .Concat(Enumerable.Range(121, 120).Select(i => Owner(i, "TP140", $"5{i:000}", status: 8, statusName: "Sold", name: $"S{i:000}", mobile: $"05011{i:00000}", projectName: "Al Ghaf")))
            .Concat(Enumerable.Range(241, 30).Select(i => Owner(i, "TP124", $"5{i:000}", status: 9, statusName: "Contract", name: $"B{i:000}", mobile: $"05011{i:00000}", projectName: "Blue Wave")))
            .ToArray();
        var (service, store) = await ArrangeAsync(owners);

        var all = await service.ListAsync(new(Unit: "5", ProjectId: 140, Status: "Contract", Phone: "05011"));
        Assert.Equal(120, all.TotalCount);                      // counted after filtering, not the 270 rows
        Assert.Equal(50, all.Items.Count);
        Assert.All(all.Items, i => Assert.Equal("Contract", i.Status));
        Assert.Equal(20, (await service.ListAsync(new(Unit: "5", ProjectId: 140, Status: "Contract", Phone: "05011", Page: 3))).Items.Count);
        Assert.Equal(50, (await service.ListAsync(new(Unit: "5", ProjectId: 140, Status: "Contract", Phone: "05011", Page: 2))).Items.Count);
        Assert.Equal(30, (await service.ListAsync(new(ProjectId: 124))).TotalCount);
    }

    [Fact]
    public void The_normalisers_trim_and_strip_the_prefixes_the_stored_number_does_not_have()
    {
        Assert.Equal("210 A", CustomerUnitsAppService.NormaliseUnit("  210    A "));
        Assert.Null(CustomerUnitsAppService.NormaliseUnit("   "));
        Assert.Null(CustomerUnitsAppService.NormaliseUnit(null));
        Assert.Equal("50111", CustomerUnitsAppService.NormalisePhone("050 111"));
        Assert.Equal("97150111", CustomerUnitsAppService.NormalisePhone("+971 50 111"));
        Assert.Equal("97150111", CustomerUnitsAppService.NormalisePhone("00971-50-111"));
        Assert.Null(CustomerUnitsAppService.NormalisePhone("050"));     // too short: nothing, not everything
        Assert.Null(CustomerUnitsAppService.NormalisePhone("abc"));
        Assert.Null(CustomerUnitsAppService.NormalisePhone(null));
    }

    [Fact]
    public async Task Phone_is_never_an_identity_two_customers_sharing_a_number_stay_two_rows()
    {
        var (service, _) = await ArrangeAsync(
        [
            Owner(1, "TP140", "101", name: "First", mobile: "0501111111"),
            Owner(2, "TP140", "102", name: "Second", mobile: "0501111111"),
        ]);
        var result = await service.ListAsync(new(Phone: "0501111111"));

        Assert.Equal(["crm:1", "crm:2"], result.Items.Select(i => i.CustomerKey).Order());
    }

    [Fact]
    public async Task Paging_is_server_side_fifty_per_page_and_a_page_past_the_end_returns_the_last_page()
    {
        var owners = Enumerable.Range(1, 120).Select(i => Owner(i, "TP140", i.ToString(), name: $"Customer {i:D3}", mobile: $"05012{i:D5}", projectName: "Al Ghaf"));
        var (service, store) = await ArrangeAsync(owners);

        var first = await service.ListAsync(new(Page: 1));
        Assert.Equal(120, first.TotalCount);
        Assert.Equal(50, first.Items.Count);
        Assert.Equal(50, first.PageSize);
        var third = await service.ListAsync(new(Page: 3));
        Assert.Equal(20, third.Items.Count);
        Assert.Empty(first.Items.Select(i => i.CrmCustomerId).Intersect(third.Items.Select(i => i.CrmCustomerId)));

        var beyond = await service.ListAsync(new(Page: 99));
        Assert.Equal(3, beyond.Page);
        Assert.Equal(20, beyond.Items.Count);
        Assert.Equal(50, (await service.ListAsync(new(Page: 0))).Items.Count);   // page < 1 is page 1
        Assert.True(store.ListReads > 0);
    }

    [Fact]
    public async Task The_project_dropdown_lists_each_project_with_Contract_or_Sold_units_once()
    {
        var (service, _) = await ArrangeAsync(Mixed());
        var projects = await service.ListProjectsAsync();

        Assert.Equal(["Al Ghaf", "Blue Wave"], projects.Projects.Select(p => p.Name));
        Assert.Equal([140, 124], projects.Projects.Select(p => p.ProjectId));
    }

    [Fact]
    public async Task When_the_synchronisation_is_switched_off_the_page_says_so_and_never_reads_the_store()
    {
        var (service, store) = await ArrangeAsync(Mixed(), enabled: false);
        var result = await service.ListAsync(new());

        Assert.Equal("NotConfigured", result.Data.Status);
        Assert.Empty(result.Items);
        Assert.Equal(0, store.ListReads);
    }

    [Fact]
    public async Task A_snapshot_that_never_loaded_is_NotLoaded_not_an_empty_list()
    {
        var (service, _) = await ArrangeAsync([]);
        var result = await service.ListAsync(new());

        Assert.Equal("NotLoaded", result.Data.Status);
        Assert.NotNull(result.Data.Message);
    }

    [Fact]
    public async Task Data_older_than_the_freshness_limit_is_Stale_but_still_shown()
    {
        var (service, store) = await ArrangeAsync(Mixed(), maxAgeMinutes: 360);
        store.LastSuccessUtc = Now.AddHours(-7);
        var result = await service.ListAsync(new());

        Assert.Equal("Stale", result.Data.Status);
        Assert.Equal(3, result.Items.Count);
        Assert.Equal(store.LastSuccessUtc, result.Data.LastSuccessUtc);
    }

    [Fact]
    public async Task A_failed_last_synchronisation_shows_the_previous_complete_data_and_says_so()
    {
        var (service, store) = await ArrangeAsync(Mixed());
        store.LastAttemptFailed = true;
        var result = await service.ListAsync(new());

        Assert.Equal("SyncFailed", result.Data.Status);
        Assert.Equal(3, result.Items.Count);
    }

    [Fact]
    public async Task An_unreadable_store_is_Unavailable_never_a_crash_and_never_an_empty_result_dressed_as_data()
    {
        var (service, store) = await ArrangeAsync(Mixed());
        store.ThrowOnList = true;
        var listed = await service.ListAsync(new());
        Assert.Equal("Unavailable", listed.Data.Status);
        Assert.Empty(listed.Items);

        store.ThrowOnList = false;
        store.ThrowOnState = true;
        Assert.Equal("Unavailable", (await service.ListAsync(new())).Data.Status);
        Assert.Equal("Unavailable", (await service.ListProjectsAsync()).Data.Status);
    }

    [Fact]
    public async Task A_customer_with_no_name_is_shown_by_its_CRM_id_not_a_blank_cell()
    {
        var (service, _) = await ArrangeAsync([Owner(5, "TP140", "101", name: null) with { FullNameEnglish = " " }]);
        Assert.Equal("CRM customer 5", Assert.Single((await service.ListAsync(new())).Items).CustomerName);
    }
}
