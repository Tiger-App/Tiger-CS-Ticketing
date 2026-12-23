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

public enum CampaignReportOutcome { Success, InvalidRequest, SnapshotExpired, NotFound }

public sealed record CampaignReportResult(CampaignReportOutcome Outcome, CampaignTrackingReportDto? Report = null, string? Error = null);

public sealed record CampaignConversationsResult(CampaignReportOutcome Outcome, CampaignConversationsDto? Page = null, string? Error = null);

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
    public const int ConversationPageSize = 50;

    /// <summary>
    /// The records behind a campaign's numbers, under the same company isolation and date range as the report. It reuses the report's read
    /// (<paramref name="snapshotId"/>) so the count matches the number clicked; if that read is gone, Genesys is read again.
    /// </summary>
    public async Task<CampaignConversationsResult> GetConversationsAsync(int campaignId, DateOnly? from, DateOnly? to, string? outcome, int page,
        Guid? snapshotId, CampaignViewer viewer, CancellationToken cancellationToken)
    {
        var filter = string.IsNullOrWhiteSpace(outcome) ? "all" : outcome.Trim().ToLowerInvariant();
        if (!CampaignOutcomeClassifier.Filters.Contains(filter))
            return new(CampaignReportOutcome.InvalidRequest, Error: $"Outcome must be one of: {string.Join(", ", CampaignOutcomeClassifier.Filters)}.");

        var request = new CampaignTrackingRequestDto(from, to, CampaignId: campaignId, SnapshotId: snapshotId);
        var result = await GetReportAsync(request, viewer, cancellationToken);
        if (result.Outcome == CampaignReportOutcome.SnapshotExpired) result = await GetReportAsync(request with { SnapshotId = null }, viewer, cancellationToken);
        if (result.Report is not { } report) return new(result.Outcome, Error: result.Error);
        // Not among the viewer's rows: unknown and not-yours answer the same.
        if (report.Rows.SingleOrDefault(r => r.CampaignId == campaignId) is not { } row || cache.Find(report.SnapshotId) is not { } snapshot)
            return new(CampaignReportOutcome.NotFound, Error: "No such campaign.");

        var matches = row.Breakdown is null ? [] : snapshot.Conversations
            .Where(c => string.Equals(c.CampaignId, row.GenesysCampaignId, StringComparison.OrdinalIgnoreCase) && CampaignOutcomeClassifier.Matches(filter, c))
            .OrderByDescending(c => c.StartUtc).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
        var number = Math.Clamp(page, 1, Math.Max(1, (matches.Count + ConversationPageSize - 1) / ConversationPageSize));
        var shown = matches.Skip((number - 1) * ConversationPageSize).Take(ConversationPageSize).ToList();

        var (contacts, note) = await ContactsAsync(shown, cancellationToken);
        var records = shown.Select(c =>
        {
            var contact = c.ContactId is null ? null : contacts.GetValueOrDefault(c.ContactId);
            var voice = c.MediaType == "voice";
            var address = c.Address;
            return new CampaignConversationDto(c.Id, c.StartUtc, contact?.Name,
                contact?.Phone ?? (address?.Contains('@') == false ? address : null),
                contact?.Email ?? (address?.Contains('@') == true ? address : null),
                CampaignOutcomeClassifier.Label(CampaignOutcomeClassifier.Classify(c), c.MediaType), c.WrapUpCodes.Count > 0 ? c.WrapUpCodes[^1] : null,
                voice ? c.Disposition : null, voice ? null : c.DeliveryStatus, c.Error, voice ? c.DurationSeconds : null);
        }).ToList();
        var reasons = matches.GroupBy(c => (Outcome: CampaignOutcomeClassifier.Label(CampaignOutcomeClassifier.Classify(c), c.MediaType),
                Code: c.WrapUpCodes.Count > 0 ? c.WrapUpCodes[^1] : null, Analysis: c.MediaType == "voice" ? c.Disposition : null,
                Delivery: c.MediaType == "voice" ? null : c.DeliveryStatus))
            .Select(g => new CampaignReasonDto(g.Key.Outcome, g.Key.Code, g.Key.Analysis, g.Key.Delivery, g.Count()))
            .OrderByDescending(r => r.Count).ToList();

        return new(CampaignReportOutcome.Success, new(campaignId, row.CampaignName, row.Company, row.Channel, filter, report.From, report.To,
            report.SnapshotId, report.FetchedAtUtc, row.Breakdown is not null, note, matches.Count, number, ConversationPageSize, reasons, records));
    }

    private async Task<(Dictionary<string, GenesysContact> Contacts, string? Note)> ContactsAsync(List<GenesysConversation> shown,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, GenesysContact>(StringComparer.OrdinalIgnoreCase);
        string? note = null;
        foreach (var list in shown.Where(c => c.ContactId is not null && c.ContactListId is not null).GroupBy(c => c.ContactListId!))
        {
            var answer = await genesys.GetContactsAsync(list.Key, list.Select(c => c.ContactId!).Distinct().ToList(), cancellationToken);
            if (!answer.IsOk) { note = answer.Detail; continue; }
            foreach (var contact in answer.Items) found[contact.Id] = contact;
        }

        return (found, note);
    }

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
            var activity = await genesys.QueryAggregatesAsync(fromUtc, toUtc, ActivityMetrics, cancellationToken);
            var conversations = await genesys.ListCampaignConversationsAsync(fromUtc, toUtc, cancellationToken);

            await discovery.SyncAsync(voice, messaging, activity.Items, now, cancellationToken);

            var snapshot = new CampaignSnapshot(Guid.NewGuid(), fromUtc, toUtc, now,
                Source("Voice campaigns", voice.Status, voice.Detail), Source("Messaging campaigns", messaging.Status, messaging.Detail),
                activity, Source("Campaign outcomes", conversations.Status, conversations.Detail),
                conversations.IsOk ? CampaignOutcomeClassifier.Count(conversations.Items) : null, conversations.Items);
            cache.Store(snapshot);
            return snapshot;
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    internal static CampaignSourceStatusDto Source(string name, GenesysReadStatus status, string? detail) => new(name, status.ToString(), detail);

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
        var executions = CampaignOutcomeClassifier.Executions(snapshot.Conversations);

        var rows = visible
            .Where(c => channel is null || c.Channel == channel)
            .Where(c => request.CompanyId is null || (request.CompanyId == 0 ? c.CampaignCompanyId is null : c.CampaignCompanyId == request.CompanyId))
            .Where(c => string.IsNullOrWhiteSpace(request.Emirate) || string.Equals(c.Emirate, request.Emirate, StringComparison.OrdinalIgnoreCase))
            .Where(c => request.DepartmentId is null || c.DepartmentId == request.DepartmentId)
            .Where(c => request.CampaignId is null || c.GenesysCampaignRecordId == request.CampaignId)
            // A campaign Genesys no longer lists stays only for periods in which it did something.
            .Where(c => !c.IsMissingFromGenesys || snapshot.Outcomes?.ContainsKey(c.GenesysCampaignId) == true
                || activity[c.GenesysCampaignId].Any(r => r.Value > 0 && r.MediaType == MediaOf(c.Channel)))
            .Select(c => Row(c, snapshot, activity[c.GenesysCampaignId],
                c.CampaignCompanyId is { } company ? companyNames.GetValueOrDefault(company, UnassignedLabel) : UnassignedLabel,
                c.DepartmentId is { } department ? departmentNames.GetValueOrDefault(department) : null,
                executions.GetValueOrDefault(c.GenesysCampaignId)))
            .OrderBy(r => r.CompanyId is null).ThenBy(r => r.Company, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Channel, StringComparer.Ordinal).ThenBy(r => r.CampaignName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var totals = rows.GroupBy(r => r.Channel).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ChannelTotalDto(g.Key, g.Count(), Total(snapshot, g.ToList())))
            .ToList();

        var summary = new CampaignSummaryDto(
            Card(CampaignChannel.Voice, channel, snapshot, rows),
            Card(CampaignChannel.Email, channel, snapshot, rows),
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
        sources.Add(snapshot.OutcomeSource);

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

    private static CampaignRowDto Row(GenesysCampaign c, CampaignSnapshot snapshot, IEnumerable<GenesysMetricRow> activity, string company, string? department,
        List<CampaignExecutionDto>? executions)
    {
        var media = MediaOf(c.Channel);
        var mine = activity.Where(r => r.MediaType == media).ToList();

        // Genesys's own metrics: what it did not return is "Not reported", never zero.
        MetricCellDto Activity(string metric)
        {
            if (!snapshot.Activity.IsOk) return MetricCellDto.Missing(StateOf(snapshot.Activity.Status));
            var values = mine.Where(r => r.Metric == metric).ToList();
            return values.Count > 0 ? MetricCellDto.Of(values.Sum(r => r.Value)) : MetricCellDto.Missing(MetricStates.NotReported);
        }

        var counts = snapshot.Outcomes is null ? null : snapshot.Outcomes.GetValueOrDefault(c.GenesysCampaignId, CampaignOutcomeCounts.None);
        // Genesys's totals report activity but no conversation came back: the outcomes are not known, which is not the same as none.
        var unmatched = counts is { Total: 0, Skipped: 0 } && snapshot.Activity.IsOk && mine.Any(r => r.Value > 0);
        if (unmatched) counts = null;
        return new(c.GenesysCampaignRecordId, c.GenesysCampaignId, c.CampaignCompanyId, company, c.Emirate, department, NameOf(c), ChannelLabel(c.Channel),
            // The last status Genesys reported; a campaign it no longer lists has no current one.
            c.IsMissingFromGenesys ? null : c.Status, c.IsMissingFromGenesys,
            unmatched ? Missing(MetricStates.NotDetermined) : counts is null ? Unread(snapshot) : Summarise(counts.Total, counts.Success, counts.Failed, counts.Pending + counts.Unknown),
            counts, Activity(Attempted), Activity(Connected),
            counts is null ? null : executions?.Max(e => e.LastUtc), counts is null ? null : executions ?? []);
    }

    private static OutcomeSummaryDto Missing(string state) =>
        new(MetricCellDto.Missing(state), MetricCellDto.Missing(state), MetricCellDto.Missing(state), null, 0);

    private static OutcomeSummaryDto Unread(CampaignSnapshot snapshot) =>
        Missing(Enum.TryParse<GenesysReadStatus>(snapshot.OutcomeSource.Status, out var status) ? StateOf(status) : MetricStates.Unavailable);

    internal static OutcomeSummaryDto Summarise(long total, long success, long failed, long unclassified)
    {
        // With attempts and not one recognised outcome, "0 succeeded, 0 failed" would be a claim nothing supports.
        if (total > 0 && success + failed == 0)
        {
            var unknown = MetricCellDto.Missing(MetricStates.NotDetermined);
            return new(MetricCellDto.Of(total), unknown, unknown, null, (int)unclassified);
        }

        // No recorded success while some attempts are unclassified: any of those may have succeeded, so "0" is not known.
        if (success == 0 && unclassified > 0)
            return new(MetricCellDto.Of(total), MetricCellDto.Missing(MetricStates.NotDetermined), MetricCellDto.Of(failed), null, (int)unclassified);

        return new(MetricCellDto.Of(total), MetricCellDto.Of(success), MetricCellDto.Of(failed),
            total == 0 ? null : Math.Round(success * 100m / total, 1), (int)unclassified);
    }

    private static OutcomeSummaryDto Total(CampaignSnapshot snapshot, List<CampaignRowDto> rows) =>
        snapshot.Outcomes is null ? Unread(snapshot)
            // A total with an unknown part is unknown.
            : rows.Any(r => r.Breakdown is null) ? Missing(MetricStates.NotDetermined)
            : Summarise(rows.Sum(r => (long)r.Breakdown!.Total), rows.Sum(r => (long)r.Breakdown!.Success), rows.Sum(r => (long)r.Breakdown!.Failed),
                rows.Sum(r => (long)(r.Breakdown!.Pending + r.Breakdown.Unknown)));

    private static OutcomeSummaryDto Card(CampaignChannel card, CampaignChannel? filter, CampaignSnapshot snapshot, List<CampaignRowDto> rows) =>
        filter is { } only && only != card ? Missing(MetricStates.FilteredOut) : Total(snapshot, rows.Where(r => r.Channel == card.ToString()).ToList());

    private OutcomeSummaryDto WhatsAppCard(CampaignChannel? filter, CampaignSnapshot snapshot, List<CampaignRowDto> rows, List<GenesysCampaign> all)
    {
        var exists = all.Any(c => c.Channel == CampaignChannel.WhatsApp);
        if ((filter is null or CampaignChannel.WhatsApp) && !exists)
        {
            if (string.Equals(options.WhatsAppActivation, "NotActivated", StringComparison.OrdinalIgnoreCase)) return Missing(MetricStates.NotActivated);
            if (snapshot.MessagingCatalog.Status != nameof(GenesysReadStatus.Ok))
            {
                return Missing(snapshot.MessagingCatalog.Status == nameof(GenesysReadStatus.PermissionDenied)
                    ? MetricStates.PermissionDenied : MetricStates.Unavailable);
            }
        }

        return Card(CampaignChannel.WhatsApp, filter, snapshot, rows);
    }
}
