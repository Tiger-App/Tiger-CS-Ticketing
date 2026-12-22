using System.Globalization;
using TigerCS.Application.Modules.CrmMessages.Dto;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Models;

public enum MessagesPanelState
{
    /// <summary>Not fetched yet: site.js replaces this placeholder when the tab opens.</summary>
    Deferred,

    /// <summary>CRM answered: the page below, which may legitimately be empty.</summary>
    Loaded,
    NotCrmCustomer,

    /// <summary>The filters were refused (a bad date range, for instance); nothing was asked of CRM.</summary>
    InvalidFilter,
    NotFound,

    /// <summary>CRM could not be reached or failed: retry may work. Never shown as "no messages".</summary>
    Unavailable,

    /// <summary>CRM refused or answered outside its contract: retrying will not fix it.</summary>
    Rejected,
    Error
}

/// <summary>What the Messages History tab renders. Every state comes from what the Api answered; nothing is filled in.</summary>
public sealed class CustomerMessagesPanel
{
    public required string CustomerKey { get; init; }
    public MessagesPanelState State { get; init; } = MessagesPanelState.Deferred;
    public CustomerMessagesDto? Data { get; init; }
    public string? Message { get; init; }
    public CustomerMessagesFilter Filter { get; init; } = CustomerMessagesFilter.None;

    /// <summary>The tab as a normal page load (no-JavaScript path, Retry, pager) — filters kept.</summary>
    public string TabHref(int? page = null) => TabHref(Filter with { Page = page ?? Filter.Page });

    public string TabHref(CustomerMessagesFilter filter) =>
        $"/Customers/{Uri.EscapeDataString(CustomerKey)}?tab={CustomerProfileTabs.Messages}{QueryOf(filter)}#messages";

    /// <summary>The same filters for the tab fragment (<c>?handler=MessagesPanel</c>).</summary>
    public string PanelHref(int page) =>
        $"/Customers/{Uri.EscapeDataString(CustomerKey)}?handler=MessagesPanel{QueryOf(Filter with { Page = page })}";

    public string ContentHref(CustomerMessageDto message) =>
        $"/Customers/{Uri.EscapeDataString(CustomerKey)}?handler=MessageContent&message={Uri.EscapeDataString(message.MessageId)}";

    private static string QueryOf(CustomerMessagesFilter f)
    {
        var parts = new List<string>();
        if (f.Type is not null) parts.Add($"mtype={Uri.EscapeDataString(f.Type)}");
        if (f.Status is not null) parts.Add($"mstatus={Uri.EscapeDataString(f.Status)}");
        if (f.From is { } from) parts.Add($"mfrom={from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (f.To is { } to) parts.Add($"mto={to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (f.Page > 1) parts.Add($"mpage={f.Page.ToString(CultureInfo.InvariantCulture)}");
        return parts.Count == 0 ? "" : "&" + string.Join('&', parts);
    }

    public bool IsFiltered => Filter.Type is not null || Filter.Status is not null || Filter.From is not null || Filter.To is not null;

    public static string FormatDate(DateTime? date) => date is { } d ? d.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture) : "—";

    /// <summary>Status pill modifier: failed messages stand out, delivered ones are calm.</summary>
    public static string StatusClass(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "failed" or "error" or "bounced" or "undelivered" or "rejected" => "messages-status--failed",
        "delivered" or "sent" or "read" or "success" => "messages-status--ok",
        _ => "messages-status--other"
    };
}
