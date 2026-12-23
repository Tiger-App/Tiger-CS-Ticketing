using TigerCS.Application.Modules.CrmMessages.Abstractions;

namespace TigerCS.Integrations.Modules.CrmIntegration;

/// <summary>
/// Fixture message history for <c>Crm:Provider = "Mock"</c> (Development/Testing only — <see cref="CrmGatewaySafety"/> refuses it
/// elsewhere), shaped like the verified <c>GetCustomerMessages</c> answer. Customer 9001 has three messages (newest first); any other
/// customer has none. Paging only — CRM offers no filters.
/// </summary>
public sealed class MockCrmCustomerMessageGateway : ICrmCustomerMessageGateway
{
    private static readonly (int CustomerId, CrmMessage Message)[] Rows =
    [
        (9001, new("7003", new DateTime(2026, 11, 20, 9, 30, 0), "WhatsApp", "+971501234567", null, "Your payment reminder", "Failed", "Number is not on WhatsApp")),
        (9001, new("7002", new DateTime(2026, 11, 12, 14, 5, 0), "SMS", "+971501234567", null, "Your receipt is ready.", "Delivered", null)),
        (9001, new("7001", new DateTime(2026, 11, 2, 8, 0, 0), "Email", "ahmed.ali@example.test", "Your Tiger contract", "Open it to see the email content", "Sent", null)),
        (9002, new("7999", new DateTime(2026, 11, 2, 8, 0, 0), "Email", "someone.else@example.test", "Someone else's message", "private", "Sent", null))
    ];

    public Task<CrmMessagePage> ListAsync(CrmMessageQuery query, CancellationToken cancellationToken = default)
    {
        var mine = Rows.Where(r => r.CustomerId == query.CustomerId).Select(r => r.Message).ToList();
        var page = mine.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToList();
        return Task.FromResult(new CrmMessagePage(mine.Count, query.Page, query.PageSize, page));
    }
}
