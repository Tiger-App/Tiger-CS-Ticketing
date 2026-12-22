using System.Data;
using System.Reflection;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Infrastructure.Modules.Collections;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>
/// The statement the Customer Units list sends to SQL Server. There is no SQL Server in the unit-test run, so what is proven here is the statement's shape and its parameters: every filter is in the
/// WHERE (so SQL Server applies it before <c>OFFSET / FETCH</c> cuts the page - nothing is filtered in memory), the unit term is a case-insensitive contains on BOTH unit number and unit code, the phone
/// is a contains on the normalised digits, user text is only ever a parameter, and LIKE wildcards typed by the user are searched literally.
/// </summary>
public sealed class CustomerUnitsSqlFilterTests
{
    private static CustomerUnitsSqlFilter.Result Build(string? unit = null, string? digits = null, int? project = null, int? status = null) =>
        CustomerUnitsSqlFilter.Build(new CrmCustomerUnitQuery(project, unit, digits, status, 1, 50));

    private static object Value(CustomerUnitsSqlFilter.Result r, string name) => r.Parameters.Single(p => p.Name == name).Value;

    [Fact]
    public void No_filters_add_no_condition_and_no_parameter()
    {
        var result = Build();
        Assert.Equal("", result.Where);
        Assert.Empty(result.Parameters);
    }

    [Fact]
    public void The_unit_term_is_a_case_insensitive_contains_on_the_number_and_the_code()
    {
        var result = Build(unit: "210");

        Assert.Contains("o.UnitNumber COLLATE Latin1_General_CI_AI LIKE @UnitLike", result.Where, StringComparison.Ordinal);
        Assert.Contains("o.UnitKey COLLATE Latin1_General_CI_AI LIKE @UnitLike", result.Where, StringComparison.Ordinal);
        Assert.Contains(" OR ", result.Where, StringComparison.Ordinal);
        Assert.Equal("%210%", Value(result, "@UnitLike"));
        Assert.DoesNotContain("210", result.Where, StringComparison.Ordinal);   // the term is a parameter, never spliced into the statement
    }

    [Theory]
    [InlineData("  210  ", "%210%")]
    [InlineData("210   A", "%210 A%")]
    [InlineData("\t210\n", "%210%")]
    public void The_unit_term_is_trimmed_and_inner_white_space_collapsed(string typed, string pattern) =>
        Assert.Equal(pattern, Value(Build(unit: typed), "@UnitLike"));

    [Theory]
    [InlineData("50%", "%50\\%%")]
    [InlineData("a_b", "%a\\_b%")]
    [InlineData("[A]", "%\\[A]%")]
    [InlineData("a\\b", "%a\\\\b%")]
    public void LIKE_wildcards_in_the_term_are_searched_literally(string typed, string pattern)
    {
        var result = Build(unit: typed);
        Assert.Equal(pattern, Value(result, "@UnitLike"));
        Assert.Contains("ESCAPE N'\\'", result.Where, StringComparison.Ordinal);
    }

    [Fact]
    public void The_phone_is_a_contains_on_the_digits_of_the_normalised_number()
    {
        var result = Build(digits: "50111");

        Assert.Contains("REPLACE(o.PhoneNorm, N'+', N'') LIKE @PhoneLike", result.Where, StringComparison.Ordinal);
        Assert.Equal("%50111%", Value(result, "@PhoneLike"));
    }

    [Fact]
    public void Only_digits_ever_reach_the_phone_pattern()
    {
        Assert.Equal("%5011%", Value(Build(digits: "50'11; --"), "@PhoneLike"));
        Assert.Empty(Build(digits: "abc").Parameters);   // nothing usable: no condition rather than a broken one
    }

    [Fact]
    public void Project_unit_and_phone_are_all_in_one_statement_joined_by_AND_so_they_combine()
    {
        var result = Build(unit: "210", digits: "50111", project: 140, status: 9);

        Assert.Equal(["@ProjectId", "@UnitLike", "@PhoneLike"], result.Parameters.Select(p => p.Name));
        Assert.Equal(140, Value(result, "@ProjectId"));
        Assert.Equal(3, result.Where.Split(" AND ", StringSplitOptions.None).Length - 1);   // one AND per filter, each added to the same WHERE
        Assert.All(result.Parameters.Where(p => p.Name != "@ProjectId"), p => Assert.Equal(SqlDbType.NVarChar, p.Type));
    }

    [Fact]
    public void The_status_and_paging_are_applied_in_the_same_statement_the_filter_is_part_of()
    {
        // The page is cut by OFFSET / FETCH over the filtered rows, and the eligible statuses are fixed in the CTE.
        var store = typeof(SqlCollectionsCrmOwnerStore);
        var cte = (string)store.GetField("CustomerUnitsCte", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

        Assert.Contains("o.LeadStatus IN (8, 9)", cte, StringComparison.Ordinal);   // Sold / Contract only, whatever the status filter says
        Assert.Contains("{0}", cte, StringComparison.Ordinal);                      // the WHERE built above lands INSIDE the CTE, i.e. before grouping, ordering and paging
    }
}
