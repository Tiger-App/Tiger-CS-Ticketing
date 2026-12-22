using TigerCS.Domain.Modules.CampaignTracking;

namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>Records campaigns Genesys knows about. Adds and refreshes; never deletes, and never touches a mapping.</summary>
public sealed class CampaignDiscovery(ICampaignTrackingRepository repository)
{
    public async Task SyncAsync(
        GenesysReadResult<GenesysCampaignInfo> voice, GenesysReadResult<GenesysCampaignInfo> messaging,
        IReadOnlyList<GenesysMetricRow> activity, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var known = (await repository.ListCampaignsAsync(cancellationToken)).ToDictionary(c => c.GenesysCampaignId, StringComparer.OrdinalIgnoreCase);

        GenesysCampaign Get(string id, CampaignChannel channel)
        {
            if (known.TryGetValue(id, out var existing)) return existing;
            var added = new GenesysCampaign(id, channel, nowUtc);
            repository.Add(added);
            known[added.GenesysCampaignId] = added;
            return added;
        }

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in voice.Items.Concat(messaging.Items))
        {
            Get(info.Id, info.Channel).Observe(info.Name, info.Channel, info.DivisionName, info.Status, nowUtc);
            listed.Add(info.Id);
        }

        // Only a complete, successful listing can say a campaign is gone.
        foreach (var campaign in known.Values.Where(c => !listed.Contains(c.GenesysCampaignId)))
        {
            if ((voice.IsOk && campaign.Channel == CampaignChannel.Voice)
                || (messaging.IsOk && campaign.Channel is CampaignChannel.Email or CampaignChannel.WhatsApp or CampaignChannel.Sms))
            {
                campaign.MarkMissing();
            }
        }

        // Activity for a campaign no listing returned (deleted since, or a listing failed) must still be reported, as Unassigned.
        foreach (var row in activity.Where(r => r.Value > 0 && r.CampaignId.Length <= GenesysCampaign.ExternalIdMaxLength))
        {
            var channel = row.MediaType switch { "voice" => CampaignChannel.Voice, "email" => CampaignChannel.Email, _ => CampaignChannel.Unknown };
            if (channel == CampaignChannel.Unknown && row.MediaType != "message") continue;
            if (known.ContainsKey(row.CampaignId)) continue;
            var campaign = Get(row.CampaignId, channel);
            if ((voice.IsOk && channel == CampaignChannel.Voice) || (messaging.IsOk && channel == CampaignChannel.Email)) campaign.MarkMissing();
        }

        await repository.SaveChangesAsync(cancellationToken);
    }
}
