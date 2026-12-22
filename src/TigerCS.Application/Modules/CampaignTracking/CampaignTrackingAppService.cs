using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Common;
using TigerCS.Domain.Modules.CampaignTracking;
using TigerCS.Domain.Modules.IdentityAndAccess;

namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>Who is asking, as far as company data isolation is concerned.</summary>
public sealed record CampaignViewer(Guid EmployeeId, IReadOnlyCollection<string> Roles)
{
    /// <summary>The roles that already see every department's figures elsewhere in TigerCS see every company here, Unassigned included.</summary>
    public static readonly IReadOnlyList<string> CrossCompanyRoles =
        [Domain.Modules.IdentityAndAccess.Roles.CsManager, Domain.Modules.IdentityAndAccess.Roles.GeneralManager,
         Domain.Modules.IdentityAndAccess.Roles.ChairmanCeo, Domain.Modules.IdentityAndAccess.Roles.SystemAdministrator];

    public bool SeesAllCompanies => Roles.Any(r => CrossCompanyRoles.Contains(r, StringComparer.Ordinal));
}

public enum CampaignReportOutcome { Success, InvalidRequest, SnapshotExpired }

public sealed record CampaignReportResult(CampaignReportOutcome Outcome, CampaignTrackingReportDto? Report = null, string? Error = null);

/// <summary>The read-only Campaign Tracking report: Genesys figures for a UAE date range, joined to the company mapping and limited to the viewer's companies.</summary>
public sealed class CampaignTrackingAppService(
    ICampaignTrackingRepository repository, IGenesysCampaignReader genesys, CampaignDiscovery discovery, CampaignSnapshotCache cache,
    CampaignTrackingOptions options, TimeProvider time)
{
    public const string AllChannels = "All";
    public const string UnassignedLabel = "Unassigned";

    /// <summary>The metrics verified against this organization.</summary>
    public static readonly IReadOnlyList<string> ActivityMetrics = ["nOutbound", "nOutboundAttempted", "nOutboundConnected"];
    private const string Attempted = "nOutboundAttempted", Connected = "nOutboundConnected";

    public async Task<CampaignReportResult> GetReportAsync(CampaignTrackingRequestDto request, CampaignViewer viewer, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var today = UaeCalendar.Today(now);
        var from = request.From ?? new DateOnly(today.Year, today.Month, 1);
        var to = request.To ?? today;
        if (to < from) return Invalid("To Date must not be before From Date.");
        if (from.Year < 2000 || to.Year > 2100) return Invalid("The dates are out of range.");
        if (to.DayNumber - from.DayNumber + 1 > options.MaxRangeDays) return Invalid($"Choose at most {options.MaxRangeDays} days.");

        var channelText = string.IsNullOrWhiteSpace(request.Channel) ? AllChannels : request.Channel.Trim();
        CampaignChannel? channel = null;
        if (!string.Equals(channelText, AllChannels, StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<CampaignChannel>(channelText, ignoreCase: true, out var parsed)
                || parsed is not (CampaignChannel.Email or CampaignChannel.Voice or CampaignChannel.WhatsApp))
            {
                return Invalid("Channel must be All, Email, Voice or WhatsApp.");
            }

            channel = parsed;
        }

        var (fromUtc, toUtc) = UaeCalendar.DayRangeUtc(from, to);
        CampaignSnapshot? snapshot;
        if (request.SnapshotId is { } snapshotId)
        {
            snapshot = cache.Find(snapshotId);
            if (snapshot is null || snapshot.FromUtc != fromUtc || snapshot.ToUtc != toUtc)
            {
                return new(CampaignReportOutcome.SnapshotExpired, Error: "Those figures are no longer held. Reload the report, then export again.");
            }
        }
        else
        {
            snapshot = await ReadAsync(fromUtc, toUtc, request.Refresh, cancellationToken);
        }

        return new(CampaignReportOutcome.Success, await BuildAsync(snapshot, from, to, channel, request, viewer, cancellationToken));

        static CampaignReportResult Invalid(string message) => new(CampaignReportOutcome.InvalidRequest, Error: message);
    }

    private async Task<CampaignSnapshot> ReadAsync(DateTime fromUtc, DateTime toUtc, bool refresh, CancellationToken cancellationToken)
    {
        await cache.Gate.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (cache.Latest(fromUtc, toUtc) is { } held)
            {
                // A failed read is retried sooner than a good one, but never in a tight loop.
                var lifetime = refresh || !held.AllOk ? options.MinRefreshSeconds : options.CacheSeconds;
                if ((now - held.FetchedAtUtc).TotalSeconds < lifetime) return held;
            }

            var voice = await genesys.ListVoiceCampaignsAsync(cancellationToken);
            var messaging = await genesys.ListMessagingCampaignsAsync(cancellationToken);
            var activity = await genesys.QueryAggregatesAsync(fromUtc, toUtc, ActivityMetrics, byDeliveryStatus: false, cancellationToken);
            var statusMetrics = StatusDefinitions().Select(d => d.Metric!).Distinct(StringComparer.Ordinal).ToList();
            var messageStatus = statusMetrics.Count == 0
                ? null
                : await genesys.QueryAggregatesAsync(fromUtc, toUtc, statusMetrics, byDeliveryStatus: true, cancellationToken);

            await discovery.SyncAsync(voice, messaging, activity.Items, now, cancellationToken);

            var snapshot = new CampaignSnapshot(Guid.NewGuid(), fromUtc, toUtc, now,
                Source("Voice campaigns", voice.Status, voice.Detail), Source("Messaging campaigns", messaging.Status, messaging.Detail),
                activity, messageStatus);
            cache.Store(snapshot);
            return snapshot;
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    internal static CampaignSourceStatusDto Source(string name, GenesysReadStatus status, string? detail) => new(name, status.ToString(), detail);

    private IEnumerable<MessageStatusDefinition> StatusDefinitions() =>
        options.MessageStatus.Values.SelectMany(d => new[] { d.Sent, d.Delivered, d.Failed }).Where(d => d is { IsUsable: true })!;

    private async Task<CampaignTrackingReportDto> BuildAsync(
        CampaignSnapshot snapshot, DateOnly from, DateOnly to, CampaignChannel? channel, CampaignTrackingRequestDto request, CampaignViewer viewer,
        CancellationToken cancellationToken)
    {
        var all = (await repository.ListCampaignsAsync(cancellationToken)).Where(c => c.Channel != CampaignChannel.Sms).ToList();
        var companies = await repository.ListCompaniesAsync(cancellationToken);
        var departments = await repository.ListDepartmentsAsync(cancellationToken);
        var granted = viewer.SeesAllCompanies
            ? []
            : (await repository.ListAccessAsync(viewer.EmployeeId, cancellationToken)).Select(a => a.CampaignCompanyId).ToHashSet();

        // Isolation first: everything below - rows, cards, totals and filter lists - is built from this set only.
        var visible = all.Where(c => viewer.SeesAllCompanies || (c.CampaignCompanyId is { } id && granted.Contains(id))).ToList();

        var companyNames = companies.ToDictionary(c => c.CampaignCompanyId, c => c.Name);
        var departmentNames = departments.ToDictionary(d => d.DepartmentId, d => d.Name);
        var activity = snapshot.Activity.Items.ToLookup(r => r.CampaignId, StringComparer.OrdinalIgnoreCase);
        var statuses = (snapshot.MessageStatus?.Items ?? []).ToLookup(r => r.CampaignId, StringComparer.OrdinalIgnoreCase);

        var rows = visible
            .Where(c => channel is null || c.Channel == channel)
            .Where(c => request.CompanyId is null || (request.CompanyId == 0 ? c.CampaignCompanyId is null : c.CampaignCompanyId == request.CompanyId))
            .Where(c => string.IsNullOrWhiteSpace(request.Emirate) || string.Equals(c.Emirate, request.Emirate, StringComparison.OrdinalIgnoreCase))
            .Where(c => request.DepartmentId is null || c.DepartmentId == request.DepartmentId)
            .Where(c => request.CampaignId is null || c.GenesysCampaignRecordId == request.CampaignId)
            // A campaign Genesys no longer lists stays only for periods in which it did something.
            .Where(c => !c.IsMissingFromGenesys || activity[c.GenesysCampaignId].Any(r => r.Value > 0 && r.MediaType == MediaOf(c.Channel)))
            .Select(c => Row(c, snapshot, activity[c.GenesysCampaignId], statuses[c.GenesysCampaignId],
                c.CampaignCompanyId is { } company ? companyNames.GetValueOrDefault(company, UnassignedLabel) : UnassignedLabel,
                c.DepartmentId is { } department ? departmentNames.GetValueOrDefault(department) : null))
            .OrderBy(r => r.CompanyId is null).ThenBy(r => r.Company, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Channel, StringComparer.Ordinal).ThenBy(r => r.CampaignName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var totals = rows.GroupBy(r => r.Channel).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ChannelTotalDto(g.Key, g.Count(), Sum(g.Select(r => r.Attempted)), Sum(g.Select(r => r.Connected)),
                Sum(g.Select(r => r.Sent)), Sum(g.Select(r => r.Failed)), Sum(g.Select(r => r.Delivered))))
            .ToList();

        var summary = new CampaignSummaryDto(
            Card(CampaignChannel.Email, channel, snapshot, rows, r => r.Connected),
            Card(CampaignChannel.Voice, channel, snapshot, rows, r => r.Attempted),
            WhatsAppCard(channel, snapshot, rows, all),
            rows.Count);

        var companyOptions = companies
            .Where(c => viewer.SeesAllCompanies ? c.IsActive || visible.Any(v => v.CampaignCompanyId == c.CampaignCompanyId) : granted.Contains(c.CampaignCompanyId))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new CampaignOptionDto(c.CampaignCompanyId, c.Name)).ToList();
        var filterOptions = new CampaignFilterOptionsDto(
            companyOptions, viewer.SeesAllCompanies, CustomerProfileEditAppService.Emirates,
            departments.Where(d => d.IsActive).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Select(d => new CampaignOptionDto(d.DepartmentId, d.Name)).ToList(),
            visible.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(c => new CampaignOptionDto(c.GenesysCampaignRecordId, NameOf(c))).ToList());

        var sources = new List<CampaignSourceStatusDto>
        {
            snapshot.VoiceCatalog, snapshot.MessagingCatalog, Source("Campaign analytics", snapshot.Activity.Status, snapshot.Activity.Detail)
        };
        if (snapshot.MessageStatus is { } status) sources.Add(Source("Message status", status.Status, status.Detail));

        return new(from, to, snapshot.FromUtc, snapshot.ToUtc, snapshot.Id, snapshot.FetchedAtUtc, options.Enabled, sources, summary, rows, totals,
            filterOptions, NoCompanyAccess: !viewer.SeesAllCompanies && granted.Count == 0);
    }

    public static string NameOf(GenesysCampaign campaign) =>
        string.IsNullOrWhiteSpace(campaign.Name) ? $"Unknown campaign ({campaign.GenesysCampaignId})" : campaign.Name;

    public static string ChannelLabel(CampaignChannel channel) => channel == CampaignChannel.Unknown ? "Messaging (type unknown)" : channel.ToString();

    private static string MediaOf(CampaignChannel channel) => channel switch
    {
        CampaignChannel.Voice => "voice",
        CampaignChannel.Email => "email",
        _ => "message"
    };

    private static string StateOf(GenesysReadStatus status) =>
        status == GenesysReadStatus.PermissionDenied ? MetricStates.PermissionDenied : MetricStates.Unavailable;

    private CampaignRowDto Row(GenesysCampaign c, CampaignSnapshot snapshot, IEnumerable<GenesysMetricRow> activity,
        IEnumerable<GenesysMetricRow> statuses, string company, string? department)
    {
        var media = MediaOf(c.Channel);
        var mine = activity.Where(r => r.MediaType == media).ToList();

        MetricCellDto Activity(string metric, bool absentIsZero)
        {
            if (!snapshot.Activity.IsOk) return MetricCellDto.Missing(StateOf(snapshot.Activity.Status));
            var values = mine.Where(r => r.Metric == metric).ToList();
            return values.Count > 0 || absentIsZero ? MetricCellDto.Of(values.Sum(r => r.Value)) : MetricCellDto.Missing(MetricStates.NotReported);
        }

        MetricCellDto Status(Func<MessageStatusDefinitions, MessageStatusDefinition?> pick)
        {
            if (c.Channel == CampaignChannel.Voice) return MetricCellDto.Missing(MetricStates.NotApplicable);
            if (!options.MessageStatus.TryGetValue(c.Channel.ToString(), out var definitions) || pick(definitions) is not { IsUsable: true } definition
                || snapshot.MessageStatus is not { } read)
            {
                return MetricCellDto.Missing(MetricStates.NotVerified);
            }

            if (!read.IsOk) return MetricCellDto.Missing(StateOf(read.Status));
            return MetricCellDto.Of(statuses
                .Where(r => r.MediaType == media && r.Metric == definition.Metric
                    && definition.DeliveryStatuses.Contains(r.DeliveryStatus ?? "", StringComparer.OrdinalIgnoreCase))
                .Sum(r => r.Value));
        }

        return new(c.GenesysCampaignRecordId, c.GenesysCampaignId, c.CampaignCompanyId, company, c.Emirate, department, NameOf(c), ChannelLabel(c.Channel),
            // The last status Genesys reported; a campaign it no longer lists has no current one.
            c.IsMissingFromGenesys ? null : c.Status, c.IsMissingFromGenesys,
            // A voice dialer campaign with no analytics group did nothing: zero. E-mail is measured by "connected"; attempts only if Genesys sends them.
            Activity(Attempted, absentIsZero: c.Channel == CampaignChannel.Voice),
            Activity(Connected, absentIsZero: c.Channel is CampaignChannel.Voice or CampaignChannel.Email),
            Status(d => d.Sent), Status(d => d.Failed), Status(d => d.Delivered));
    }

    private static MetricCellDto Sum(IEnumerable<MetricCellDto> cells)
    {
        var list = cells.ToList();
        if (list.All(c => c.Value is not null)) return MetricCellDto.Of(list.Sum(c => c.Value!.Value));
        // A total with an unknown part is unknown: a partial sum would read as the whole figure.
        return MetricCellDto.Missing(list.First(c => c.Value is null).State);
    }

    private static MetricCellDto Card(CampaignChannel card, CampaignChannel? filter, CampaignSnapshot snapshot, List<CampaignRowDto> rows,
        Func<CampaignRowDto, MetricCellDto> column)
    {
        if (filter is { } only && only != card) return MetricCellDto.Missing(MetricStates.FilteredOut);
        if (!snapshot.Activity.IsOk) return MetricCellDto.Missing(StateOf(snapshot.Activity.Status));
        return Sum(rows.Where(r => r.Channel == card.ToString()).Select(column));
    }

    private MetricCellDto WhatsAppCard(CampaignChannel? filter, CampaignSnapshot snapshot, List<CampaignRowDto> rows, List<GenesysCampaign> all)
    {
        if (filter is { } only && only != CampaignChannel.WhatsApp) return MetricCellDto.Missing(MetricStates.FilteredOut);
        var exists = all.Any(c => c.Channel == CampaignChannel.WhatsApp);
        if (!exists && string.Equals(options.WhatsAppActivation, "NotActivated", StringComparison.OrdinalIgnoreCase))
            return MetricCellDto.Missing(MetricStates.NotActivated);
        if (!options.MessageStatus.TryGetValue(nameof(CampaignChannel.WhatsApp), out var definitions) || definitions.Sent is not { IsUsable: true }
            || snapshot.MessageStatus is not { } read)
        {
            return MetricCellDto.Missing(MetricStates.NotVerified);
        }

        if (!read.IsOk) return MetricCellDto.Missing(StateOf(read.Status));
        if (!exists && snapshot.MessagingCatalog.Status != nameof(GenesysReadStatus.Ok))
        {
            return MetricCellDto.Missing(snapshot.MessagingCatalog.Status == nameof(GenesysReadStatus.PermissionDenied)
                ? MetricStates.PermissionDenied : MetricStates.Unavailable);
        }

        return Sum(rows.Where(r => r.Channel == nameof(CampaignChannel.WhatsApp)).Select(r => r.Sent));
    }
}
