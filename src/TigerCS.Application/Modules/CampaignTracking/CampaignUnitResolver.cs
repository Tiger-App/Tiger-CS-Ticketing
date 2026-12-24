using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Domain.Modules.Collections;

namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>One record to find the project and unit of.</summary>
public sealed record UnitSubject(string Key, GenesysContact? Contact, string? ContactId, string? Phone, string? Email);

public sealed record UnitResolution(IReadOnlyDictionary<string, CampaignUnitDto> Units, string? Note);

/// <summary>
/// The project and unit of campaign records, from the most campaign-specific source that has them: the dialer contact's own columns,
/// then what TigerCS uploaded with that contact, then the CRM owner snapshot matched on the exact phone number (or e-mail).
/// A unit is named only when it is the one verified unit: several units, or several customers on one number, are never narrowed by guessing.
/// </summary>
public sealed class CampaignUnitResolver(ICampaignTrackingRepository repository, ICollectionsCrmOwnerStore crm, ILogger<CampaignUnitResolver> logger)
{
    public const string FromContact = "Campaign contact data";
    public const string FromUpload = "TigerCS campaign upload";
    public const string FromCrm = "CRM (customer's only unit)";

    public async Task<UnitResolution> ResolveAsync(IReadOnlyList<UnitSubject> subjects, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, CampaignUnitDto>(StringComparer.Ordinal);
        var uploaded = (await repository.ListDispatchedUnitsAsync(
                subjects.Where(s => s.ContactId is not null && Clean(s.Contact?.UnitCode) is null).Select(s => s.ContactId!).ToList(), cancellationToken))
            .ToLookup(u => u.GenesysContactId, StringComparer.OrdinalIgnoreCase);

        var open = new List<(UnitSubject Subject, string? Project, string Phone, string Email)>();
        foreach (var subject in subjects)
        {
            var project = Clean(subject.Contact?.Project);
            if (Clean(subject.Contact?.UnitCode) is { } unit)
            {
                result[subject.Key] = new(project, unit, FromContact);
                continue;
            }

            var mine = subject.ContactId is null ? [] : uploaded[subject.ContactId]
                .Where(u => Clean(u.UnitCode) is not null)
                .Select(u => new CampaignRelatedUnitDto(u.ProjectName.Trim(), u.UnitCode.Trim())).Distinct().ToList();
            if (mine.Count == 1)
            {
                result[subject.Key] = new(Clean(mine[0].Project) ?? project, mine[0].UnitCode, FromUpload);
                continue;
            }

            if (mine.Count > 1)
            {
                result[subject.Key] = Several(project, mine, FromUpload, $"This contact was uploaded for {mine.Count} units");
                continue;
            }

            open.Add((subject, project, CollectionsContactNormalizer.NormalizePhone(subject.Phone ?? ""),
                CollectionsContactNormalizer.NormalizeEmail(subject.Email ?? "")));
        }

        var note = await FromCrmAsync(open, result, cancellationToken);
        return new(result, note);
    }

    private async Task<string?> FromCrmAsync(List<(UnitSubject Subject, string? Project, string Phone, string Email)> open,
        Dictionary<string, CampaignUnitDto> result, CancellationToken cancellationToken)
    {
        if (open.Count == 0) return null;
        IReadOnlyList<CrmContactUnit> owned = [];
        string? note = null;
        try
        {
            if ((await crm.GetStateAsync(cancellationToken)).Loaded)
            {
                owned = await crm.FindUnitsByContactAsync(
                    open.Select(o => o.Phone).Where(p => p.Length > 0).Distinct().ToList(),
                    open.Select(o => o.Email).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), cancellationToken);
            }
            else note = "CRM unit data has not been loaded yet, so units could not be looked up in CRM.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never the exception's message: it can carry server or login names.
            logger.LogWarning("The CRM unit lookup for Campaign Tracking failed ({ExceptionType}).", ex.GetType().Name);
            note = "CRM unit data could not be read, so units could not be looked up in CRM.";
        }

        var byPhone = owned.Where(u => u.PhoneNorm.Length > 0).ToLookup(u => u.PhoneNorm, StringComparer.Ordinal);
        var byEmail = owned.Where(u => u.EmailNorm.Length > 0).ToLookup(u => u.EmailNorm, StringComparer.OrdinalIgnoreCase);
        foreach (var (subject, project, phone, email) in open)
        {
            if (note is not null)
            {
                result[subject.Key] = new(project, null, null, "Unit not available");
                continue;
            }

            var matches = phone.Length > 0 ? byPhone[phone].ToList() : [];
            if (matches.Count == 0 && email.Length > 0) matches = byEmail[email].ToList();
            if (matches.Count == 0)
            {
                result[subject.Key] = new(project, null, null, "No CRM unit matches this contact");
                continue;
            }

            if (matches.Select(m => m.CustomerId).Distinct().Count() > 1)
            {
                result[subject.Key] = new(project, null, null, "Several CRM customers share this contact; unit not chosen");
                continue;
            }

            var units = matches.GroupBy(m => m.UnitId).Select(g => g.First())
                .Select(m => new CampaignRelatedUnitDto(Clean(m.ProjectName) ?? m.ProjectCode, m.UnitNumber))
                .Distinct().OrderBy(u => u.Project, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.UnitCode, StringComparer.OrdinalIgnoreCase).ToList();
            // The campaign data names a project: only the customer's units of that project are related to it.
            if (project is not null && units.Where(u => string.Equals(u.Project, project, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } ofProject)
                units = ofProject;
            result[subject.Key] = units.Count == 1
                ? new(project ?? units[0].Project, units[0].UnitCode, FromCrm)
                : Several(project, units, "CRM", $"Campaign unit unavailable: customer has {units.Count} units");
        }

        return note;
    }

    private static CampaignUnitDto Several(string? project, List<CampaignRelatedUnitDto> units, string source, string note)
    {
        var projects = units.Select(u => u.Project).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new(project ?? (projects.Count == 1 ? Clean(projects[0]) : null), null, source, note, units);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
