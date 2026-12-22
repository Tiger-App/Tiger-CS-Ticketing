namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>
/// The Campaign Tracking report's Genesys Cloud connection (<c>CampaignTracking</c>). Read-only. Disabled by default. The client id and secret are
/// secrets: supply them through user-secrets or environment variables, never a committed file.
/// </summary>
public sealed class CampaignTrackingOptions
{
    public const string SectionName = "CampaignTracking";

    public bool Enabled { get; set; }
    public string LoginBaseUrl { get; set; } = "https://login.mypurecloud.de";
    public string ApiBaseUrl { get; set; } = "https://api.mypurecloud.de";
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 20;
    /// <summary>The budget for one whole read from Genesys, retries and waits included.</summary>
    public int OverallTimeoutSeconds { get; set; } = 60;
    /// <summary>Retries of one request after 429, 5xx or a dropped connection.</summary>
    public int MaxRetries { get; set; } = 2;
    /// <summary>The longest Retry-After that is waited out; a longer one is reported as rate limited instead.</summary>
    public int MaxRetryAfterSeconds { get; set; } = 20;
    /// <summary>How long one read of Genesys is reused for the same date range.</summary>
    public int CacheSeconds { get; set; } = 300;
    /// <summary>Refresh does not read Genesys again within this many seconds of the last read of the same range.</summary>
    public int MinRefreshSeconds { get; set; } = 30;
    public int MaxRangeDays { get; set; } = 186;

    /// <summary><c>Unknown</c>, <c>NotActivated</c> or <c>Activated</c>. "Not Activated" is shown only when this says so and no WhatsApp campaign or activity exists.</summary>
    public string WhatsAppActivation { get; set; } = "Unknown";

    /// <summary>
    /// Message-level figures (Sent / Delivered / Failed) per channel ("Email", "WhatsApp"). Empty by default: which Genesys metric and delivery statuses mean
    /// "sent", "delivered" or "failed" has not been verified against this organization, so the report says "Not verified" rather than guessing.
    /// </summary>
    public Dictionary<string, MessageStatusDefinitions> MessageStatus { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MessageStatusDefinitions
{
    public MessageStatusDefinition? Sent { get; set; }
    public MessageStatusDefinition? Delivered { get; set; }
    public MessageStatusDefinition? Failed { get; set; }
}

/// <summary>One verified figure: the sum of <see cref="Metric"/> over the analytics rows whose deliveryStatus is one of <see cref="DeliveryStatuses"/>.</summary>
public sealed class MessageStatusDefinition
{
    public string? Metric { get; set; }
    public List<string> DeliveryStatuses { get; set; } = [];

    public bool IsUsable => !string.IsNullOrWhiteSpace(Metric) && DeliveryStatuses.Count > 0;
}
