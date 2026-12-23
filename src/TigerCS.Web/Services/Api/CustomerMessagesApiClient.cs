using System.Globalization;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CrmMessages.Dto;

namespace TigerCS.Web.Services.Api;

/// <summary>
/// Calls TigerCS.Api's <c>api/customers/{customerKey}/messages</c> route: the Customer Details Messages History tab's page of messages.
/// Never CRM directly — the Api owns the CRM credential and the access checks.
/// </summary>
public sealed class CustomerMessagesApiClient(HttpClient httpClient, ILogger<CustomerMessagesApiClient> logger) : ApiClientBase(httpClient, logger)
{
    public Task<ApiResult<CustomerMessagesDto>> ListAsync(string customerKey, int page, CancellationToken cancellationToken) =>
        GetAsync<CustomerMessagesDto>(
            $"api/customers/{Uri.EscapeDataString(customerKey)}/messages?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}", cancellationToken);
}
