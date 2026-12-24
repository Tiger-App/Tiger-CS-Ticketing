namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>One read of Genesys for one date range. Company mappings are applied when a report is built, never stored here.</summary>
public sealed record CampaignSnapshot(
    Guid Id, DateTime FromUtc, DateTime ToUtc, DateTime FetchedAtUtc,
    CampaignSourceStatusDto VoiceCatalog, CampaignSourceStatusDto MessagingCatalog,
    GenesysReadResult<GenesysMetricRow> Activity, CampaignSourceStatusDto OutcomeSource, IReadOnlyDictionary<string, CampaignOutcomeCounts>? Outcomes,
    IReadOnlyList<GenesysConversation> Conversations)
{
    /// <summary>Dialer contacts already read for this snapshot (null: no longer in its list), so search and export do not fetch them again.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, GenesysContact?> Contacts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool AllOk => VoiceCatalog.Status == nameof(GenesysReadStatus.Ok) && MessagingCatalog.Status == nameof(GenesysReadStatus.Ok)
        && Activity.IsOk && Outcomes is not null;
}

/// <summary>
/// Keeps recent reads in memory (per server process) so filtering, the Excel export and several users do not each query Genesys, and so the export
/// carries exactly the figures that were on screen. <see cref="Gate"/> lets only one read run at a time.
/// </summary>
public sealed class CampaignSnapshotCache
{
    /// <summary>Kept small: a snapshot holds every conversation of its period, numbers and addresses included.</summary>
    private const int Capacity = 10;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);
    private readonly List<CampaignSnapshot> _snapshots = [];

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public CampaignSnapshot? Find(Guid id)
    {
        lock (_snapshots) return _snapshots.FirstOrDefault(s => s.Id == id);
    }

    public CampaignSnapshot? Latest(DateTime fromUtc, DateTime toUtc)
    {
        lock (_snapshots) return _snapshots.LastOrDefault(s => s.FromUtc == fromUtc && s.ToUtc == toUtc);
    }

    public void Store(CampaignSnapshot snapshot)
    {
        lock (_snapshots)
        {
            _snapshots.RemoveAll(s => snapshot.FetchedAtUtc - s.FetchedAtUtc > Retention);
            _snapshots.Add(snapshot);
            if (_snapshots.Count > Capacity) _snapshots.RemoveAt(0);
        }
    }
}
