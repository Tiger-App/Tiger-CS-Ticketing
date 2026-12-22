using TigerCS.Application.Modules.CrmMessages.Abstractions;

namespace TigerCS.Integrations.Modules.CrmIntegration;

/// <summary>
/// Fixture message history for <c>Crm:Provider = "Mock"</c> (Development/Testing only — <see cref="CrmGatewaySafety"/> refuses it
/// elsewhere), shaped like CRM's <c>GetCustomerMessages</c> answers. Customer 9001 has an email, an SMS and a failed WhatsApp
/// message; any other customer has none. Filtering and paging behave like CRM's contract (newest first, inclusive dates).
/// </summary>
public sealed class MockCrmCustomerMessageGateway : ICrmCustomerMessageGateway
{
    private sealed record Row(int CustomerId, CrmMessage Message, string? Html);

    private static readonly Row[] Rows =
    [
        new(9001, new("7003", new DateTime(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc), "WhatsApp", "+971501234567", null, "Your payment reminder", "Failed", "Number is not on WhatsApp", false), null),
        new(9001, new("7002", new DateTime(2026, 11, 12, 14, 5, 0, DateTimeKind.Utc), "SMS", "+971501234567", null, "Your receipt is ready.", "Delivered", null, false), null),
        new(9001, new("7001", new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc), "Email", "ahmed.ali@example.test", "Your Tiger contract", "<p>Dear customer, your contract is attached.</p>", "Sent", null, true),
            "<p>Dear customer, your contract is attached.</p>"),
        new(9002, new("7999", new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc), "Email", "someone.else@example.test", "Someone else's message", "private", "Sent", null, true), "<p>private</p>")
    ];

    public Task<CrmMessagePage> ListAsync(CrmMessageQuery query, CancellationToken cancellationToken = default)
    {
        var mine = Rows.Where(r => r.CustomerId == query.CustomerId).Select(r => r.Message).ToList();
        var filtered = mine
            .Where(m => query.Type is null || string.Equals(m.Type, query.Type, StringComparison.OrdinalIgnoreCase))
            .Where(m => query.Status is null || string.Equals(m.Status, query.Status, StringComparison.OrdinalIgnoreCase))
            .Where(m => query.DateFrom is null || (m.SentDate is { } d && DateOnly.FromDateTime(d) >= query.DateFrom))
            .Where(m => query.DateTo is null || (m.SentDate is { } d2 && DateOnly.FromDateTime(d2) <= query.DateTo))
            .OrderByDescending(m => m.SentDate)
            .ToList();
        var page = filtered.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToList();
        return Task.FromResult(new CrmMessagePage(
            query.CustomerId, filtered.Count, query.Page, query.PageSize, page,
            mine.Select(m => m.Type).Distinct().ToList(), mine.Select(m => m.Status!).Distinct().ToList()));
    }

    public Task<CrmMessageContent?> GetContentAsync(int customerId, long messageId, CancellationToken cancellationToken = default)
    {
        var row = Rows.FirstOrDefault(r => r.CustomerId == customerId && r.Message.MessageId == messageId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Task.FromResult(row?.Html is { } html
            ? new CrmMessageContent(row.Message.MessageId, row.Message.Type, row.Message.Subject, true, html)
            : null);
    }
}
