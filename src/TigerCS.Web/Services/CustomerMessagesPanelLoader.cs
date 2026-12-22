using TigerCS.Web.Models;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Services;

/// <summary>Builds the Messages History tab from TigerCS.Api's <c>/api/customers/{key}/messages</c>: each Api outcome becomes its own state.</summary>
public sealed class CustomerMessagesPanelLoader(CustomerMessagesApiClient messages)
{
    public static CustomerMessagesPanel Deferred(string customerKey, CustomerMessagesFilter filter) =>
        new() { CustomerKey = customerKey, State = MessagesPanelState.Deferred, Filter = filter };

    public async Task<CustomerMessagesPanel> LoadAsync(string customerKey, CustomerMessagesFilter filter, string? filterProblem, CancellationToken cancellationToken)
    {
        CustomerMessagesPanel Panel(MessagesPanelState state, string? message = null) =>
            new() { CustomerKey = customerKey, State = state, Message = message, Filter = filter };

        if (filterProblem is not null)
        {
            return Panel(MessagesPanelState.InvalidFilter, filterProblem);
        }

        var result = await messages.ListAsync(customerKey, filter, cancellationToken);
        if (result.IsSuccess && result.Value is { } data)
        {
            return data.Status switch
            {
                "Ready" => new CustomerMessagesPanel { CustomerKey = customerKey, State = MessagesPanelState.Loaded, Data = data, Filter = filter },
                "NotCrmCustomer" => Panel(MessagesPanelState.NotCrmCustomer, data.Message),
                _ => Panel(MessagesPanelState.Error)
            };
        }

        return result.Outcome switch
        {
            ApiOutcome.NotFound or ApiOutcome.Forbidden => Panel(MessagesPanelState.NotFound, "This customer could not be found."),
            ApiOutcome.ValidationError => Panel(MessagesPanelState.InvalidFilter, result.Detail ?? "Those filters were not accepted."),
            ApiOutcome.ServiceUnavailable or ApiOutcome.Unreachable => Panel(MessagesPanelState.Unavailable, result.Detail),
            ApiOutcome.BadGateway => Panel(MessagesPanelState.Rejected, result.Detail),
            _ => Panel(MessagesPanelState.Error, result.Detail)
        };
    }
}
