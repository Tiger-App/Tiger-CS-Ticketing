using System.Data;
using System.Text;
using TigerCS.Application.Modules.Collections.Abstractions;

namespace TigerCS.Infrastructure.Modules.Collections;

/// <summary>
/// The WHERE clause of the Customer Units list, built from the already-normalised <see cref="CrmCustomerUnitQuery"/>. Every filter is applied by SQL Server before the
/// <c>OFFSET / FETCH</c> page is cut, so nothing is loaded into memory to be filtered. Values are always parameters; the only text spliced into the statement is fixed.
/// <list type="bullet">
/// <item><b>Unit number / code</b>: <i>contains</i> on <c>UnitNumber</c> OR <c>UnitKey</c> (the unit code), case-insensitive (<c>Latin1_General_CI_AI</c> forced on both columns, whatever their own collation),
/// with <c>%</c>, <c>_</c>, <c>[</c> and <c>\</c> in the term escaped so they are searched literally.</item>
/// <item><b>Phone</b>: digits contained in the digits of the normalised phone (<c>PhoneNorm</c>, E.164) - so <c>050 123</c>, <c>50123</c> and <c>+97150123</c> all find +971501234567.</item>
/// <item><b>Project</b>: exact id. <b>Eligibility</b>: Sold (8) / Contract (9) only, fixed in the statement.</item>
/// </list>
/// </summary>
public static class CustomerUnitsSqlFilter
{
    public sealed record Parameter(string Name, SqlDbType Type, int Size, object Value);

    public sealed record Result(string Where, IReadOnlyList<Parameter> Parameters);

    /// <summary>Escapes a LIKE term (escape character <c>\</c>) so the user's text is matched literally.</summary>
    public static string EscapeLike(string term) =>
        term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal);

    /// <summary>Trim, and collapse any run of white space to one space (what a user did not mean to type).</summary>
    public static string CleanTerm(string term) => string.Join(' ', term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static Result Build(CrmCustomerUnitQuery query)
    {
        var where = new StringBuilder();
        var parameters = new List<Parameter>();
        if (query.ProjectId is { } projectId)
        {
            where.Append(" AND o.ProjectId = @ProjectId");
            parameters.Add(new("@ProjectId", SqlDbType.Int, 0, projectId));
        }
        if (!string.IsNullOrWhiteSpace(query.Unit))
        {
            where.Append(" AND (o.UnitNumber COLLATE Latin1_General_CI_AI LIKE @UnitLike ESCAPE N'\\' OR o.UnitKey COLLATE Latin1_General_CI_AI LIKE @UnitLike ESCAPE N'\\')");
            parameters.Add(new("@UnitLike", SqlDbType.NVarChar, 210, "%" + EscapeLike(CleanTerm(query.Unit)) + "%"));
        }
        var digits = new string((query.PhoneDigits ?? "").Where(char.IsAsciiDigit).ToArray());
        if (digits.Length > 0)
        {
            where.Append(" AND REPLACE(o.PhoneNorm, N'+', N'') LIKE @PhoneLike");
            parameters.Add(new("@PhoneLike", SqlDbType.NVarChar, 60, "%" + digits + "%"));
        }
        return new(where.ToString(), parameters);
    }
}
