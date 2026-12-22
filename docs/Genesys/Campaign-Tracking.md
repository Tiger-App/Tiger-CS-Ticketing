# Campaign Tracking (Genesys Cloud, read-only)

A report of Genesys e-mail, voice and WhatsApp outbound campaigns across companies, at **Performance → Campaign Tracking** (`/CampaignTracking`), with a
configurable campaign-to-company mapping at `/CampaignTracking/Mapping`. It ships **switched off**. It does not change Collections campaign sending, CRM,
ticketing or the existing Genesys integrations.

![Campaign Tracking](campaign-tracking/campaign-tracking.png)

Screenshots come from a local run against a stand-in Genesys serving the November 2026 test figures. Campaign names, the sixth voice campaign and the
voice "Connected" numbers are fixtures, not organization data. See also
[the mapping page](campaign-tracking/campaign-mapping.png).

## Genesys calls

| Purpose | Call | Permission on the OAuth client |
|---|---|---|
| Token | `POST {login}/oauth/token` (`client_credentials`) | – |
| Voice campaigns | `GET /api/v2/outbound/campaigns?pageSize=100&pageNumber=n` | `outbound:campaign:view` |
| E-mail / WhatsApp campaigns | `GET /api/v2/outbound/messagingcampaigns?pageSize=100&pageNumber=n` | any of `outbound:messagingCampaign:view`, `outbound:emailCampaign:view`, `outbound:whatsAppCampaign:view` |
| Figures | `POST /api/v2/analytics/conversations/aggregates/query` (a read), grouped by `outboundCampaignId`, `mediaType` | `analytics:conversationAggregate:view` |

Nothing else is called. Use a client whose role has view permissions only. A WhatsApp campaign is recognised by `whatsAppConfig` on the messaging campaign,
so WhatsApp campaigns appear without code changes once they exist and the client holds `outbound:whatsAppCampaign:view`. SMS campaigns are not reported.

- Dates are UAE days: 1–30 November 2026 is `2026-10-31T20:00Z/2026-11-30T20:00Z`. Long ranges are read in 31-day windows.
- Tokens are cached server-side, renewed before expiry and once after a 401. 429 honours `Retry-After`; 429/5xx/timeouts are retried a limited number of times.
- A listing that cannot be read completely is reported as failed; campaigns are marked "No longer in Genesys" only after a complete listing.
- Credentials, tokens and response bodies are never logged or returned.

## What the columns mean

| Column | Voice | E-mail | WhatsApp |
|---|---|---|---|
| Attempted | `nOutboundAttempted` | only if Genesys returns it, else "Not reported" | only if returned |
| Connected | `nOutboundConnected` | `nOutboundConnected` | only if returned |
| Sent / Failed / Delivered | N/A | **Not verified** until configured | **Not verified** until configured |

Status is the `campaignStatus` of the last campaign listing (On, Off, Complete, Forced off, ...).

A figure with no value shows why: *Not verified, Not reported, Not Activated, No permission, Unavailable, N/A*. It is never shown as zero. A zero means
Genesys answered and there was no activity. A total with any unknown part is unknown. Channels are totalled separately and never added together.

Summary cards: E-mail Outbound Connected (`nOutboundConnected`), Voice Call Attempts (`nOutboundAttempted`), WhatsApp Sent, Total Campaigns (rows matching the
filters). A card for a channel excluded by the filter shows "Filtered out".

## Access and company isolation

| Who | Sees | Can map |
|---|---|---|
| System Administrator, CS Manager | all companies and Unassigned | yes |
| General Manager, Chairman/CEO | all companies and Unassigned | no |
| Anyone granted `CampaignTracking.View` | only companies added for them under *Company access*; none means nothing | only with `CampaignTracking.Manage` |

The permissions work with the existing per-user grant/deny overrides (a deny beats the role). Company access is managed by a System Administrator. Someone
with `CampaignTracking.Manage` sees every campaign's name on the mapping page, without figures. TigerCS had no per-user company permission before this, so
company access is new and applies to this report only.

## Companies and mapping

The Genesys campaign ID is the key. New campaigns are found when the report is loaded or refreshed, or with *Get campaigns from Genesys*, and start as
**Unassigned**. Neither the division nor the name decides ownership. Six companies are seeded: Tiger Properties, Tasleeh, Sabeel, Hirmas (the four that exist
on tickets), Holiday Homes and Samaya; more can be added on the mapping page. The other names in the requirement are combinations:

| Requirement | Company | plus |
|---|---|---|
| Hirmas Dubai / Sharjah | Hirmas | Emirate |
| Tasleeh Dubai / Sharjah | Tasleeh | Emirate |
| Sabeel Customer Service / Leasing | Sabeel | Department |

After go-live, map the 11 current campaigns to Tiger Properties and leave Emirate empty until it is confirmed. No campaign ID or mapping is in code.

## TigerCS API

All under `/api/campaign-tracking`, staff JWT required.

| Method and path | Permission | Result |
|---|---|---|
| `GET ?from&to&companyId&emirate&departmentId&campaignId&channel&refresh&snapshotId` | `CampaignTracking.View` | 200 report; 400 bad dates/channel; 409 snapshot expired |
| `GET /mappings?discover=true` | `CampaignTracking.Manage` | campaigns, companies, departments, emirates, source status |
| `PUT /mappings/{campaignId}` `{companyId, emirate, departmentId}` | Manage | 204; 400; 404 |
| `PUT /mappings/company` `{campaignIds, companyId}` | Manage | 204; 400; 404 (all or none) |
| `POST /companies`, `PUT /companies/{companyId}` `{name, isActive}` | Manage | 204; 400; 404; 409 duplicate |
| `GET`, `POST {employeeId, companyId}`, `DELETE /{employeeId}/{companyId}` on `/company-access` | System Administrator | 200 / 204 |

Dates are `yyyy-MM-dd` (default: current month to today, at most 186 days). `channel` is `All`, `Email`, `Voice` or `WhatsApp`. `companyId=0` is Unassigned.
Each figure is `{ "value": 1993, "state": "Reported" }` or `{ "value": null, "state": "NotVerified" }`. `sources[]` says which Genesys reads worked. Export
Excel is a web-page download that reuses the report's `snapshotId`, so the file holds the figures on screen.

## Configuration (TigerCS.Api)

Set secrets through environment variables or the host's secret store, never in `appsettings.json`.

| Key (`CampaignTracking__…`) | Default | Notes |
|---|---|---|
| `Enabled` | `false` | Turn on only when the deployment is approved |
| `ClientId`, `ClientSecret` | empty | A client of its own, separate from the sending integration |
| `LoginBaseUrl`, `ApiBaseUrl` | `login.` / `api.mypurecloud.de` | Region |
| `RequestTimeoutSeconds`, `OverallTimeoutSeconds` | 20, 60 | Per request, and per Genesys read including retries |
| `MaxRetries`, `MaxRetryAfterSeconds` | 2, 20 | |
| `CacheSeconds`, `MinRefreshSeconds`, `MaxRangeDays` | 300, 30, 186 | |
| `WhatsAppActivation` | `NotActivated` in appsettings | Set to `Unknown` or `Activated` when that changes; an existing WhatsApp campaign overrides it |
| `MessageStatus` | `{}` | See below |

TigerCS.Web needs no new setting.

### Turning on Sent / Delivered / Failed

Only after the definition has been checked against a known send in Genesys. Each figure is a metric plus the delivery statuses to count, per channel. The
names below show the shape and are **not** a verified definition:

```json
"MessageStatus": { "WhatsApp": { "Sent": { "Metric": "oMessageCount", "DeliveryStatuses": [ "Sent" ] } } }
```

Delivery statuses overlap (a delivered message was also sent), so choose them deliberately.

## Running it locally

All commands run from `src/`. User secrets load only in the Development environment (the launch profiles set it).

1. Secrets, on the **TigerCS.Api** project (the Web app never needs them):

```bash
dotnet user-secrets --project TigerCS.Api set "CampaignTracking:ClientId" "<client id>"
```

```bash
dotnet user-secrets --project TigerCS.Api set "CampaignTracking:ClientSecret" "<client secret>"
```

```bash
dotnet user-secrets --project TigerCS.Api set "CampaignTracking:Enabled" "true"
```

2. Database. `dotnet ef` does **not** read user secrets: it uses `TIGERCS_DESIGN_TIME_CONNECTION` or a built-in default. Pass the local
connection string the Api uses, so the migration cannot go to a different database:

```bash
dotnet ef database update --project TigerCS.Infrastructure --startup-project TigerCS.Api --connection "<local ConnectionStrings:TigerCsDatabase>"
```

3. Start both apps, each in its own terminal, then open `https://localhost:7219/CampaignTracking`.

```bash
dotnet run --project TigerCS.Api --launch-profile https
```

```bash
dotnet run --project TigerCS.Web --launch-profile https
```

4. On **Campaign Mapping**, tick campaigns (the header box ticks all unassigned ones), choose the company and press **Assign to ticked**.
   Emirate and department are left as they are. For the first 11 campaigns there is also `Map_GenesysCampaigns_TigerProperties.sql`, a dry run by default.

| The page says | Cause |
|---|---|
| "The Campaign Tracking tables are missing" | The migration was not applied to the database the Api uses |
| "TigerCS.Api did not answer" | The Api is not running, or `TigerCsApi:BaseUrl` points elsewhere |
| "has no Campaign Tracking endpoint" | An older Api build is running |
| "integration is switched off" | `CampaignTracking:Enabled` is not `true` |
| "client credentials are not configured" | `ClientId` or `ClientSecret` is missing |
| "must be full addresses" | `LoginBaseUrl` or `ApiBaseUrl` lacks `https://` |
| "could not be loaded right now" | Another Api error: read the Api console |

## Database

Migration `20261222085439_AddCampaignTracking` adds `CampaignCompanies` (6 rows), `CampaignCompanyAccess` and `GenesysCampaigns`. No existing table changes.

| Script (repository root) | Use |
|---|---|
| `AddCampaignTracking.sql` | EF idempotent forward script |
| `Deploy_TigerCS_PROD_AddCampaignTracking.sql` | guarded Production deployment, dry run by default |
| `Rollback_AddCampaignTracking.sql` | drops the three tables and the history row (mappings and company access are lost) |

## Remaining limitations and unverified items

- **Not tested against the real Genesys organization.** All tests use a stand-in built from the official API definitions and your November figures. Before
  enabling, compare one real month with Genesys (expected: e-mail connected 3,777; voice attempts 3,306 for November 2026).
- **Unverified:** Sent, Delivered and Failed for e-mail and WhatsApp; WhatsApp figures of any kind; e-mail Attempted.
- WhatsApp Sent stays "Not verified" after activation until `MessageStatus` is configured.
- Snapshots are held in memory per API instance. With several instances and no sticky routing, an export can answer "figures expired"; reload and export again.
- Discovery happens on demand; there is no scheduled job.
- Figures are conversation aggregates by campaign. They are not the dialer's contact-list progress counts.
- If Genesys is very slow on every call, a report can take a few minutes before it shows "Unavailable".
