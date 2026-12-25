# Campaign Tracking (Genesys Cloud, read-only)

A report of Genesys e-mail, voice and WhatsApp outbound campaigns across companies, at **Performance → Campaign Tracking** (`/CampaignTracking`), with a
configurable campaign-to-company mapping at `/CampaignTracking/Mapping`. It ships **switched off**. It does not change Collections campaign sending, CRM,
ticketing or the existing Genesys integrations.

![Campaign Tracking](campaign-tracking/campaign-tracking.png)

Screenshots come from a local run against a stand-in Genesys serving test figures. Campaign names, the sixth voice campaign and
every outcome count are made up, not organization data. See also
[the mapping page](campaign-tracking/campaign-mapping.png).

## Genesys calls

| Purpose | Call | Permission on the OAuth client |
|---|---|---|
| Token | `POST {login}/oauth/token` (`client_credentials`) | – |
| Voice campaigns | `GET /api/v2/outbound/campaigns?pageSize=100&pageNumber=n` | `outbound:campaign:view` |
| E-mail / WhatsApp campaigns | `GET /api/v2/outbound/messagingcampaigns?pageSize=100&pageNumber=n` | any of `outbound:messagingCampaign:view`, `outbound:emailCampaign:view`, `outbound:whatsAppCampaign:view` |
| Genesys campaign metrics | `POST /api/v2/analytics/conversations/aggregates/query` (a read), grouped by `outboundCampaignId`, `mediaType` | `analytics:conversationAggregate:view` |
| Outcomes | `POST /api/v2/analytics/conversations/details/query` (a read), conversations with an `outboundCampaignId`, 7-day windows, 100 per page | `analytics:conversationDetail:view` |
| Customer names on the details page | `POST /api/v2/outbound/contactlists/{id}/contacts/bulk` (a read), 50 per request: for the records on screen, or for all of a campaign's records on a search or records export | `outbound:contact:view` |

Nothing else is called. Use a client whose role has view permissions only. A WhatsApp campaign is recognised by `whatsAppConfig` on the messaging campaign,
so WhatsApp campaigns appear without code changes once they exist and the client holds `outbound:whatsAppCampaign:view`. SMS campaigns are not reported.

- Dates are UAE days: 1–30 November 2026 is `2026-10-31T20:00Z/2026-11-30T20:00Z`. Long ranges are read in 31-day windows.
- Tokens are cached server-side, renewed before expiry and once after a 401. 429 honours `Retry-After`; 429/5xx/timeouts are retried a limited number of times.
- A listing that cannot be read completely is reported as failed; campaigns are marked "No longer in Genesys" only after a complete listing.
- Credentials, tokens and response bodies are never logged or returned.

## What the columns mean

One conversation is one attempt. The dialer's own skips (`…-SKIPPED` wrap-up codes, externally throttled) are not attempts.

| Column | Voice | E-mail and WhatsApp |
|---|---|---|
| Total Attempts | conversations of the campaign that started in the period | same |
| Success | a person answered | the message was **sent** (not necessarily delivered) |
| Failed | answering machine + busy + no answer + technical failure | sending failed |
| Success Rate | Success / Total Attempts | same |

The list shows Company, Campaign Name (channel underneath), Sending Date, Total, Success, Failed and Details, latest sending date first. Campaigns
with a reported zero attempts are hidden until *Show them*; Total Campaigns still counts them, and the Excel export still lists them. Clicking a campaign
or *Details* opens its own view: status, Unknown, Pending, delivery, success rate, sending days, and under *Technical details* the raw values Genesys
recorded. Emirate, Department and Campaign are under *Advanced Filters*.

How a conversation is classified, in order:

1. **Voice wrap-up code**: `ININ-OUTBOUND-LIVE-VOICE` success; `-MACHINE`; `-BUSY`; `-NO-ANSWER`, `-DECLINED` no answer; `-SIT-*`, `-FAX`, `-NETWORK-BLOCKED`,
   `-NUMBER_COULD_NOT_BE_DIALED`, `-NO-ACTIVE-EDGES`, `-INVALID-PHONE-NUMBER` technical. Otherwise the last part of the call analysis `dispositionName`
   (`person`, `machine`, `busy`, `noanswer`, `fax`, `sit`). If none of these decides, the call is a success when all three of these are recorded:
   the session metric `nConnected` of 1, a `dispositionName` ending `.lineconnected`, and `ININ-OUTBOUND-TRANSFERRED-TO-FLOW`.
2. **Message wrap-up code**: `OUTBOUND-MESSAGE-SENT` success; `-FAILED`, invalid address or number, blank or too long failed. Otherwise `deliveryStatus`.
   The analyzer `speech.person` also counts as a person when there is no readable `dispositionName`.
3. A voice conversation that ended without ever connecting and has no recognised result is read from its **SIP code**: 486, 600 busy; 408, 480, 487, 603
   no answer; 404, 410, 484, 488, 500, 502, 503, 504 technical failure.
4. Anything else is **Pending** (not ended, open for 24 hours at most) or **Unknown** (ended, or stale, with no recognised outcome). Both count in Total
   Attempts but never as Success or Failed; the rate is marked `*`. Attempts = Success + Failed + Unknown + Pending.

The records show a readable **Reason**; conversation id, wrap-up code, call analysis and SIP code are under *View* on each row.

When no success is recorded but some attempts are unclassified, Success shows *Not determined*, not 0: any of them may have succeeded.

**Voice success is a successful connection, not confirmed human contact.** It is the operational definition for agentless campaigns: the call
connected to the AI outbound flow, or a person answered. The campaign view and the Excel export show how many of the successes had a person
confirmed (`ININ-OUTBOUND-LIVE-VOICE` or a person detection). A recorded machine, busy, no-answer or technical result is always a failure, even
with the three connection signals; with only some of them the call stays Unknown. Postman requests 3 and 4 show what the response set transfers.

If a campaign has attempts and none is recognised, Success and Failed show *Not determined*; so do all its outcomes if Genesys's totals report
activity and no conversation comes back. If any page of the conversations cannot be read, every outcome
shows *No permission* or *Unavailable*: partial counts are never shown. A zero means Genesys answered and there was nothing. Channels are totalled separately.

*Genesys attempted / connected* in the breakdown are `nOutboundAttempted` / `nOutboundConnected`, kept for comparison. `nOutboundConnected` is not used as
success: an answered machine also connects.

## Sending dates and records

- **Sending Date** is the start of the campaign's latest conversation in the selected period, in UAE time. A campaign with none shows `—`. It never comes
  from the campaign's creation or modification date. The campaign's breakdown lists each day it sent, with counts.
- Each count of a campaign opens `/CampaignTracking/Details`: 50 records a page, outcome cards that filter them, and a search on name, phone, e-mail, project and unit
  code. *Export Excel* there writes every record matching the card and search. `GET /api/campaign-tracking/{campaignId}/conversations` (`search`, `all`)
  serves it, under the report's company isolation.
- Name, phone and e-mail come from the dialer's contact list. If a contact was removed from the list, or `outbound:contact:view` is missing, the
  record still appears, with the dialled number or address where the conversation has one.
- **Project and Unit Code** come from, in order: the contact list's own columns (`ProjectName`/`Project`, `UnitCode`/`UnitNumber`/`UnitNo`/`Unit`/
  `ApartmentNumber`/`ApartmentNo`/`Apartment`); the TigerCS Collections upload of that contact; the CRM owner snapshot, matched on the exact phone number
  (else e-mail). A unit is named only when it is the only verified one. A customer with several units is shown them all with none chosen; a number shared by
  several customers gives no unit. The CRM lookup needs the Collections CRM owner snapshot to have been loaded.
- Anyone who may view a campaign may see its customers' details, including units found in CRM (no `CustomerUnits.View` is needed). They are held in the Api's memory for up to 30 minutes, never stored or logged.

## Checking the figures with Postman

Import `TigerCS-Campaign-Outcomes.postman_collection.json`, set `clientId` and `clientSecret` (keep them in Postman; do not commit them), then run 0, 1, 2 (and 3, 4 for the voice response set).
It is filtered to the first 11 campaign ids and UAE November 2026. Request 2 prints, per campaign, how many conversations carried each wrap-up code, call
analysis result and delivery status; compare with the page's breakdown.

**Voice results and Unknown calls:** run 0, then 5 (6 for the code mappings). Request 5 covers the 6 voice campaigns, applies the same
rules as TigerCS and prints a `CAMPAIGN` line each and a `TOTALS` line (success, failures by reason, unknown, pending, success rate), the custom wrap-up code and flow outcome names, and one counted row per combination of what Genesys
recorded. It prints no phone numbers, names or conversation ids. Set `from`, `to` and `queryFrom` to the period shown in Campaign Tracking.
The client needs `analytics:conversationDetail:view`, `routing:wrapupCode:view`, `architect:flowOutcome:view` and, for 6,
`outbound:wrapUpCodeMapping:view`.

Request 5 ends with `REPORT COMPLETE` only when every page announced the same `totalHits` and that many different conversations arrived;
otherwise it prints `INCOMPLETE`. The app likewise shows *Unavailable* when a window returns fewer conversations than announced.

**November 2026 acceptance** (Tiger Properties voice campaigns, 1–30 November, UAE). These are results read from Genesys on 25 December 2026
with a corrected copy of request 5, to compare against; nothing in the application contains them.

| Total Attempts | Success | Failed | Unknown | Pending | Success Rate |
|---|---|---|---|---|---|
| 3,306 | 1,154 | 2,152 | 0 | 0 | 34.91% |

Check them on the Campaign Tracking **Voice** card with From 1 Nov, To 30 Nov and Company *Tiger Properties*, on each campaign's row and view,
and in the Excel export. The Management Dashboard shows only each company's latest sending day, so compare it with that day's row in the
campaign view.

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
Each figure is `{ "value": 1993, "state": "Reported" }` or `{ "value": null, "state": "NotDetermined" }`. `sources[]` says which Genesys reads worked. Export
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
| `DetailTimeoutSeconds` | 140 | For reading all conversations of the period (10–150) |

TigerCS.Web needs no new setting.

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

4. On **Campaign Mapping**, tick campaigns (find or filter first; the header box ticks all unassigned ones shown), choose the company,
   optionally an emirate and department (*Keep current* leaves them), and press **Assign to ticked**. For the first 11 campaigns there is also `Map_GenesysCampaigns_TigerProperties.sql` with their ids, a dry run by default.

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

- **Outcome counting has not been run against the real Genesys organization.** Tests use a stand-in built from the official API definitions. Check with the
  Postman collection: which wrap-up codes and `dispositionName` values actually occur, and attempts against 3,306 voice / 3,777 e-mail for November 2026.
  Attempts counted from conversations need not equal those aggregate metrics.
- Only the `machine` form of `dispositionName` is in the official API definitions; the other endings above are assumed until seen.
- No WhatsApp conversation has been seen: it follows the message rules.
- Reading conversations takes one request per 100 per week of range. A very long or very busy range can show *Unavailable*; choose a shorter one.
- Snapshots are held in memory per API instance. With several instances and no sticky routing, an export can answer "figures expired"; reload and export again.
- Discovery happens on demand; there is no scheduled job.
- Project/unit resolution and the SIP-code rule have not been run against the real Genesys organization or CRM data either.
- Figures are per conversation. They are not the dialer's contact-list progress counts.
- If Genesys is very slow on every call, a report can take a few minutes before it shows "Unavailable".
