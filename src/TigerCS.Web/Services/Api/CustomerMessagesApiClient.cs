using System.Globalization;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CrmMessages.Dto;

namespace TigerCS.Web.Services.Api;

/// <summary>
/// Calls TigerCS.Api's <c>api/customers/{customerKey}/messages</c> routes: the Customer Details Messages History tab's list and
/// the content of one message. Never CRM directly — the Api owns the CRM credential and the access checks.
/// </summary>
public sealed class CustomerMessagesApiClient(HttpClient httpClient, ILogger<CustomerMessagesApiClient> logger) : ApiClientBase(httpClient, logger)
{
    public Task<ApiResult<CustomerMessagesDto>> ListAsync(string customerKey, CustomerMessagesFilter filter, CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(filter.Type)) query.Add($"type={Uri.EscapeDataString(filter.Type)}");
        if (!string.IsNullOrWhiteSpace(filter.Status)) query.Add($"status={Uri.EscapeDataString(filter.Status)}");
        if (filter.From is { } from) query.Add($"from={from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (filter.To is { } to) query.Add($"to={to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        query.Add($"page={filter.Page.ToString(CultureInfo.InvariantCulture)}");
        return GetAsync<CustomerMessagesDto>($"{Base(customerKey)}?{string.Join('&', query)}", cancellationToken);
    }

    public Task<ApiResult<CustomerMessageContentDto>> GetContentAsync(string customerKey, string messageId, CancellationToken cancellationToken) =>
        GetAsync<CustomerMessageContentDto>($"{Base(customerKey)}/{Uri.EscapeDataString(messageId)}/content", cancellationToken);

    private static string Base(string customerKey) => $"api/customers/{Uri.EscapeDataString(customerKey)}/messages";
}

/// <summary>The Messages History filters and page, as the agent chose them.</summary>
/// <param name="Type">Message type.</param>
/// <param name="Status">Status.</param>
/// <param name="From">First day.</param>
/// <param name="To">Last day.</param>
/// <param name="Page">1-based page.</param>
public sealed record CustomerMessagesFilter(string? Type, string? Status, DateOnly? From, DateOnly? To, int Page)
{
    public static CustomerMessagesFilter None { get; } = new(null, null, null, null, 1);

    /// <summary>Parses the query-string form; returns the first thing wrong with it, or null.</summary>
    public static CustomerMessagesFilter Parse(string? type, string? status, string? from, string? to, int? page, out string? problem)
    {
        problem = null;
        DateOnly? f = null, t = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (DateOnly.TryParseExact(from.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) f = d;
            else problem = "The 'from' date is not a valid date.";
        }

        if (!string.IsNullOrWhiteSpace(to))
        {
            if (DateOnly.TryParseExact(to.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) t = d;
            else problem ??= "The 'to' date is not a valid date.";
        }

        if (problem is null && f is { } a && t is { } b && a > b)
        {
            problem = "The 'from' date must not be after the 'to' date.";
        }

        return new CustomerMessagesFilter(
            string.IsNullOrWhiteSpace(type) ? null : type.Trim(), string.IsNullOrWhiteSpace(status) ? null : status.Trim(), f, t, page is > 0 ? page.Value : 1);
    }
}
