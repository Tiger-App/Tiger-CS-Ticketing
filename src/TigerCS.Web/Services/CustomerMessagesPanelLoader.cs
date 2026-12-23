using TigerCS.Web.Models;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Services;

/// <summary>Builds the Messages History tab from TigerCS.Api's <c>/api/customers/{key}/messages</c>: each Api outcome becomes its own state.</summary>
public sealed class CustomerMessagesPanelLoader(CustomerMessagesApiClient messages)
{
    public static CustomerMessagesPanel Deferred(string customerKey, int page) =>
        new() { CustomerKey = customerKey, State = MessagesPanelState.Deferred, Page = page };

    public async Task<CustomerMessagesPanel> LoadAsync(string customerKey, int page, CancellationToken cancellationToken)
    {
        CustomerMessagesPanel Panel(MessagesPanelState state, string? message = null) =>
            new() { CustomerKey = customerKey, State = state, Message = message, Page = page };

        var result = await messages.ListAsync(customerKey, page, cancellationToken);
        if (result.IsSuccess && result.Value is { } data)
        {
            return data.Status switch
            {
                "Ready" => new CustomerMessagesPanel { CustomerKey = customerKey, State = MessagesPanelState.Loaded, Data = data, Page = page },
                "NotCrmCustomer" => Panel(MessagesPanelState.NotCrmCustomer, data.Message),
                _ => Panel(MessagesPanelState.Error)
            };
        }

        return result.Outcome switch
        {
            ApiOutcome.NotFound or ApiOutcome.Forbidden => Panel(MessagesPanelState.NotFound, "This customer could not be found."),
                        ApiOutcome.ServiceUnavailable or ApiOutcome.Unreachable => Panel(MessagesPanelState.Unavailable, result.Detail),
            ApiOutcome.BadGateway => Panel(MessagesPanelState.Rejected, result.Detail),
            _ => Panel(MessagesPanelState.Error, result.Detail)
        };
    }
}
