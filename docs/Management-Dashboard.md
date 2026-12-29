# Management Dashboard and ticket company

A standalone `/ManagementDashboard` page (the operational `/Dashboard` and Collections Campaigns are untouched) summarising tickets per company and department. Hirmas (Dubai) and Sabeel (Sharjah) are separate configured companies; **for now all Leasing is reported under Sabeel** (below).

## Who can use it

| Who | Access | Navigation item |
|---|---|---|
| Management, CS Manager, System Administrator | by role | yes, first |
| General Manager, Chairman/CEO | only with an explicit grant of `ManagementDashboard.View` (Administration → Users → Manage Permissions) | no |
| Everyone else | refused, with or without a grant | no |

Only Management users land on the dashboard after sign-in; CS Manager and System Administrator keep their usual landing page. An explicit denial of `ManagementDashboard.View` refuses anyone except a System Administrator. No other grant (for example `Reports.View`) opens the dashboard.
Enforced on the API (`ManagementDashboard` policy on `api/management-dashboard/*`), again inside `ManagementDashboardAppService`, and on the Web (`/ManagementDashboard` folder policy). The Excel export and the ticket drill-downs read through the same authorized API calls.

### The Management role and the `amer` account

Executive monitoring only. `amer` signs in with the ordinary Identity login and lands on `/ManagementDashboard`.

* **Views:** tickets (all departments), dashboards, Team Performance, Campaign Tracking (all companies) and the Excel export. No Collections, Administration or Employee Reviews access.
* **Read-only:** the API refuses every request other than GET/HEAD/OPTIONS from a Management account, even with a per-user grant. The only exceptions are changing its own password and logout.
* **Never operational:** no department or queue, no second role, cannot be assigned a ticket or be picked as a routing or approval target, and is left out of Team Performance and employee reviews.
* **No operational messages, by rule:** staff notifications to a Management account are skipped (`Reason=ReadOnlyRecipient`), and the e-mail and SMS senders refuse its address or number, even if one is added later. There is no staff WhatsApp or in-app channel.

### Provisioning `amer` in production

Do this after the new API and Web are deployed. No migration is needed; the command creates the `Management` role if missing.

1. Take a full backup of the database.
2. On the server, set the connection string in the shell's environment only (not in a file or the command line arguments).
3. Create a folder only you can read for the credentials file. On Linux the file is created owner-only; **on Windows it inherits the folder's permissions**, so restrict the folder first.
4. Dry run (writes nothing; must show `WouldCreate ... roles=[Management]` and `dept=-`):

```
dotnet run --project src/TigerCS.ProductionSeeder -- provision-staff --target production --roster management
```

5. Apply:

```
dotnet run --project src/TigerCS.ProductionSeeder -- provision-staff --target production --roster management --apply \
  --confirm-production TGAESHJDBP02/TigerCS_Ticketing --backup-confirmed \
  --actor-email <active System Administrator> --credentials-out <new file in the restricted folder>
```

6. The password (20 random characters) is only in that file. Pass it to the account holder over a secure channel, have them change it at first sign-in (profile → Change password; nothing forces this), then delete the file.
7. Sign in as `amer`: it must land on the Management Dashboard. Do not give the account an e-mail, phone, department or second role.

Running it again changes nothing (`AlreadyExists`); it does not reset the password. To remove access, deactivate the account in Administration → Users.

## Companies and departments (configuration)

The companies are the `CampaignCompanies` rows; `CompanyDepartments` says which departments belong to each. A ticket is placed by one rule (`ManagementStructure.CompanyIdOf`, and its SQL form):

1. A recorded company of **Sabeel or Hirmas** (the companies with a shared department) decides, wherever the ticket currently sits. A shared intake queue such as the Call Center never takes it over.
2. Inside HCS or SCS, any recorded company decides (a Tiger Properties ticket moved into HCS stays Tiger Properties).
3. Otherwise the current department decides, when it belongs wholly to one company.
4. Otherwise the ticket is Unclassified. A company is never guessed.

| Company | Departments | Condition |
|---|---|---|
| Tiger Properties | CS, COL, REG, HO, CC, ACC | every ticket with no Sabeel/Hirmas company (and HCS/SCS tickets recorded as Tiger Properties) |
| Tasleeh | FM | every ticket with no Sabeel/Hirmas company (and HCS/SCS tickets recorded as Tasleeh) |
| Sabeel (Sharjah) | SCS | the department is Sabeel's own |
| Sabeel (Sharjah) | LCS, and anywhere else | the ticket's recorded company is Sabeel |
| Hirmas (Dubai) | HCS | the department is Hirmas's own |
| Hirmas (Dubai) | LCS, and anywhere else | the ticket's recorded company is Hirmas |
| Unclassified | - | anything else, including an LCS ticket with neither company recorded |

A company card lists its configured departments, then any other department currently holding its tickets (for example the Call Center), so the rows add up to the card. To add a department to a company, insert a `CompanyDepartments` row (`RequiresTicketCompany = 0` for a department that belongs to that company alone). There is no admin screen for this.

## All Leasing is reported under Sabeel (for now)

This rule is applied on top of the table above, on every read: cards, departments, drill-downs, company filter, company dashboard and Excel export.

* A **Leasing ticket** is one whose originating or current department is `LCS`, or whose request type belongs to `LCS`. It is reported under Sabeel, whatever its emirate or recorded company, historical tickets included.
* Every ticket the table above would give Hirmas (a recorded Hirmas company, or the HCS department) is also reported under Sabeel. Hirmas stays configured and shows zero.
* Each ticket is in exactly one company, so overall totals do not change.
* Nothing stored changes: not `Tickets.Company`, ownership, routing, transfers, departments or workflows. Campaign Tracking is not affected.
* To restore the split, set `TicketCompanyRules.LeasingReportingCompany` to null.

`Review_TigerCS_PROD_UnclassifiedLeasing_ReadOnly.sql` lists the previously Unclassified tickets and which of them the rule now counts.

## Hirmas and Sabeel Customer Services (HCS, SCS)

`Tiger Properties Customer Services` (`CS`) and the shared Leasing department (`LCS`) are unchanged.

### What the code does

* A ticket created under `HCS` is recorded as Hirmas, under `SCS` as Sabeel. A Leasing Location is not accepted for them.
* The existing classification rule applies too: a ticket with no company that is classified into one of them gets that company.
* **Transfers, routing, Call Center intake, assignment, escalation and closure are unchanged.** Transfers into or out of `HCS`/`SCS` are not restricted and never change the recorded company.
* A campaign mapped to one company cannot be given the other company's Customer Services department, singly or in bulk.
* Categories, request types, staff, assignment rules, routing and SLA policies are per department, using the existing features.

### What the script creates

`Deploy_TigerCS_PROD_AddHirmasSabeelCustomerServices.sql` (`@DryRun = 1` by default): for each of the two, the department, its `CompanyDepartments` row, and the default General category, request type and published workflow every department except Collections has. No members, permissions, assignment rules, Genesys or Queueing mappings, SLA rows or company access. No existing row is changed.

### To configure after the script (nothing is assumed)

| Item | Where |
|---|---|
| Staff and department heads | Administration > Departments / users |
| Request types, approvals, assignment rule, SLA override per priority | `api/admin/request-types/...` |
| Department workflow settings | Administration |
| Genesys queue to department mapping, Queueing mapping | `api/admin/genesys/queue-mappings`, Queueing configuration |
| Categories beyond General | **no admin endpoint exists**: they need a reviewed script or importer |

Without its own SLA override a department uses the global policy for the priority.

### Impact analysis

| Area | Effect |
|---|---|
| Existing tickets | No data change. Reporting change: an open or closed ticket recorded as Sabeel/Hirmas now counts under that company even when it sits in CS, CC or another department (before: under that department's company). |
| Call Center intake | Unchanged workflow: a new HCS/SCS ticket that needs a person still goes to the shared Call Center queue first. It counts under its own company, and Call Center staff see it. |
| Visibility | Permissions unchanged. Department Heads, Reporting Users and employees are limited to their own departments or tickets. CS Agents see their own. **CS Supervisor, CS Manager, General Manager, Chairman/CEO and System Administrator see every company.** Limiting them by company would be a permission change. |
| Customer directory and history | Not company-scoped. Not changed here. |
| Dashboard | HCS and SCS appear in filters, statistics, drill-downs, campaign mapping and the Excel export once the script has run. |

### Release order and rollback

1. Run `Deploy_TigerCS_PROD_AddCompanyDepartments.sql` if not yet applied.
2. Deploy the API and Web build. An older build would not record the company of an HCS/SCS ticket.
3. Run the HCS/SCS script as a dry run, review the listed rows, then commit.
4. Add staff and configuration.

Rollback: deactivate the two departments. Delete rows only while no ticket or user refers to them.

### Reporting limitations (accurate figures would need a workflow change)

* A ticket is recorded with the company of the department it was **created** in. One logged under `CS` and then moved to `HCS`/`SCS`, including a Genesys conversation classified later, still reports as Tiger Properties.
* A ticket moved into `HCS`/`SCS` with no recorded company counts under that company only while it sits there.
* A ticket created under `HCS`/`SCS` and moved elsewhere (including Call Center intake) keeps its company.

### Open items

* **Transfers into LCS** keep the company the ticket already has (for example Tiger Properties). Asking for the location on transfer would be a workflow change.

Check before release: how many tickets become Unclassified.

```sql
SELECT t.Company, t.TicketStatus, COUNT(*) FROM Tickets t JOIN Departments d ON d.DepartmentId = t.CurrentDepartmentId
WHERE d.Code = 'LCS' GROUP BY t.Company, t.TicketStatus ORDER BY t.Company, t.TicketStatus;
```

## Company classification (persisted data, unchanged)

Persisted on the ticket as `Tickets.Company` (`tinyint NULL`: 1 Tiger Properties, 2 Tasleeh, 3 Sabeel, 4 Hirmas, NULL Unclassified). Rules live in `TicketCompanyRules`; no CRM project, property or residence data is used.

| Department (code) | Company |
|---|---|
| Customer Service (`CS`), Collections (`COL`) | Tiger Properties |
| Facilities Management (`FM`) | Tasleeh |
| Leasing Customer Services (`LCS`) | Leasing Location **Sharjah → Sabeel**, **Dubai → Hirmas** |
| Hirmas Customer Services (`HCS`), Sabeel Customer Services (`SCS`) | Hirmas, Sabeel |
| any other department | Unclassified (never guessed) |

* **Creation** (manual wizard, `POST /api/tickets`, Genesys, Queueing): `CreateTicketRequestDto.LeasingLocation`. Mandatory for people and the API when the ticket is for Leasing (422 `leasing-location-required` / `-invalid`), rejected for other departments. Automated intake may omit it: the ticket is created without a company; an automated Leasing ticket with no usable location also takes the default (General) classification so it waits in the reclassification flow.
* **The wizard** shows the Leasing Location select only for Leasing Customer Services (required, server re-validated) and a read-only Company field. Ticket Details shows the company read-only.
* **Classification** (`POST /api/tickets/{id}/classification`, optional `leasingLocation`): a ticket with no company gets the company of the department it ends up in; one that ends in Leasing needs the location. A company already assigned is never changed.
* **Manual option** (`POST /api/tickets/{id}/leasing-location`): CS Supervisor, CS Manager, General Manager, System Administrator, or a Department Head of the ticket's department. Sets Unclassified/Sabeel/Hirmas only (never Tiger Properties or Tasleeh); audited as `SetLeasingLocation`.
* **Transfers** never touch `Company`. **Historical tickets**: the migration backfills by *originating* department code (CS/COL → 1, FM → 2); Leasing and every other department stay NULL.

## Layout (executive redesign)

UI only: no calculation, classification, authorization, filter, export or drill-down changed, and there is no migration. The page carries the operational Dashboard's `.dashboard-workspace` and `.dashboard-compact` classes; its own rules under `.mgmt-exec` in `site.css` set layout and chart marks only.

* The same visual identity as `/Dashboard`: background, cards, KPI icon tiles, panel headers, buttons, fields, content width, and the same hues for charts and bars. Change the look on the Dashboard's rules and tokens, not here.
* One KPI band: **Selected period** (Received, Closure Rate, SLA Compliance, Customer Satisfaction) and **Current backlog** (Open, Awaiting Closure, SLA Breached).
* A company comparison table: Received (with share and bar), Closed, Human / AI / Other, Closure Rate, SLA, CSAT, Open, Awaiting, Breached. Unclassified is a row only when it has tickets.
* **Show departments** opens the detail table with every company and department figure, and the totals.
* A Human / AI / Other resolution chart with the Closed total.
* Campaigns: every campaign with a sending in the selected period, with name, company, channel, sending date, Attempts, Success, Failed and Unknown (pending or unrecognised), with each share of attempts.
* **Sources & closures** opens the source, closed-by and employee closure lists.
* Charts and bars are SVG: the Content Security Policy does not allow `style` attributes.
* **N/A** (never 0% or 0.0) when nothing can be measured. Red marks SLA breaches and failures.

## Ticket Review drill-downs, hover states and the company detail layout

* **Every Ticket Review KPI opens the tickets behind it** (`/ManagementDashboard/Tickets?company=…&metric=…&dateFrom=…&dateTo=…`), on the overall strip, each group card and the company detail:
  * **Reviewed** (`metric=Reviewed`): the closed tickets in the range with a submitted customer review of the ticket's current cycle (and the notification mode's kind), each with its score, comment, requested / submitted dates (UAE) and last assignee.
  * **Not Reviewed** (`metric=NotReviewed`): the closed tickets in the range with no such review (the standard ticket list).
  * **Average Review Score** (`metric=ReviewScore`): the same set as Reviewed, headed by its mean; the card is a link only while a score exists (N/A has nothing to open).
* **Same numbers by construction.** The counts (`Reviewed`, `NotReviewed` on `ManagementCompanyStatsDto`) and the lists are built in `ManagementDashboardQueryRepository` from the operational Dashboard's own predicates (`LatestClosureBetween` + `InClosureCategory(Reviewed | NotReviewed)`), grouped / filtered by the same `ManagementGrouping`, over the same UAE range. The list total is `TotalCount`; `Reviewed + Not Reviewed = Closed` for every group, and the average of a list equals the card's score (tests walk every page of every group and metric). Access is unchanged: the management roles only, on the API policy, in the application service and on the Web gate.
* **Open a ticket** from any drill-down: the ticket number and an **Open** button link to `/Tickets/{id}`.
* **Hover / pointer:** a clickable KPI card (`kpi-card--link`) lifts, strengthens its border and fills its icon; group-card figures, the review score and the Closed by / Reviews chips highlight on hover. Non-clickable figures (SLA Compliance, N/A) do nothing on hover.
* **Operational Dashboard parity:** the Average Review Score there now opens the same Reviewed Tickets modal as the Reviewed count (Not Reviewed already linked to its ticket queue). No count, filter or formula changed.
* **Company detail layout fix:** the page reuses the operational Dashboard's `.dashboard-workspace` styles (the breakdown cards, glyph sizes and KPI grid are defined only there, so the page previously rendered oversized SVGs and unstyled, nested cards) and its Closed in Selected Period section (`_DashboardClosureSection`). The plain (non-link) KPI cards were also rendered through a dynamic tag name that left them unclosed, nesting each inside the previous card; links and plain cards are now separate elements.
* The Excel export is unchanged (it still carries the figures it always had).

## Figures (same definitions as the operational Dashboard)

Total = created in the UAE date range; Open and SLA Breached = the current active backlog; Closed, Closed by Human/AI and Average Review Score = the closure KPIs over the latest-closure date in the range; SLA Compliance is the **Team Performance report's calculation**, not a new one: Met / (Met + breach events) x 100 over the finalized SLA clock cycles (First Response and Resolution) whose event falls in the date range, from the report's own event source (`TeamPerformanceAppService.GetReportedSlaFactsAsync` -> `GetSlaEventsAsync`) and over the employees the report lists (active, never a service identity). Pending clocks are not evaluated. Each fact is grouped by the ticket's reporting group, so the groups plus Unclassified add up to the report's totals row, event for event (tested). Hover the figure to see Met x of y evaluated.

## Deploying

`Deploy_TigerCS_PROD_AddTicketCompany.sql` (dry run by default) adds the column/index and the backfill; run it before the new API/Web build. EF script: `AddTicketCompany.sql`.

`Deploy_TigerCS_PROD_AddCompanyDepartments.sql` (dry run by default) creates and fills `CompanyDepartments`. **Run it before the new API/Web build**: the dashboard needs the table. EF script: `AddCompanyDepartments.sql`. Neither has been run, and no SQL Server was available to test them.

## Filters, closure statistics and campaign summary

### Filters

From, To, Company, Emirate and Department. Choosing a company offers only its departments. Company and Department narrow every ticket figure, drill-down, campaign summary and the Excel export (Department is the ticket's current department). **Emirate applies to Campaign Tracking only**: tickets record no emirate (the Leasing Location is not an emirate field and is not used as one). The page says so when an emirate is selected.

Whoever may use the page (above) reads every department's tickets. The campaign section additionally needs `CampaignTracking.View` and applies Campaign Tracking's own company isolation.

### Created versus closed

| Figure | Tickets counted |
|---|---|
| Received (Total), Tickets by Source | created in the period |
| Closed, Closed By, Employee Closures | currently Closed, latest closure in the period |
| Closure Rate | created in the period and closed now / created in the period |
| Open | current backlog, any age |

A reopened ticket that is still open is not counted as closed. A ticket closed again is counted once, against its latest closure.

### Source

The channel of the ticket's originating interaction, listed from the `Channels` table. Tickets without one show as "Not recorded". The seeded channels include no "Email" or "Manual" entry. A manually created ticket carries whatever channel the agent picked.

### Closed by

Decided from the latest closing audit entry, never from the assignee (`ClosureAttribution`).

| Result | Evidence |
|---|---|
| Human Agent / Employee | `Close`, or a Queueing System closure that names the employee |
| AI | `AutoCloseByAi` |
| System | inactivity, document delivery and AI-only time limit closures; service or integration accounts |
| Customer | shown as "Not recorded": no workflow lets a customer close a ticket |
| Unknown | no closing audit entry (for the current closure), no actor, or a Queueing System closure that names no employee |

Queueing System closures with no employee may include genuine automatic cancellations; the data cannot tell them apart.

### Campaigns

Without chosen dates the campaigns cover **the current calendar month, the first to today, UAE time** (Campaign Tracking's own default), while the ticket figures keep their last-30-days default. Choosing dates applies them to both. The panel's title shows its period.

Every campaign with activity in the period is listed, one row each, with its last sending date and its figures for the period; a campaign Genesys reports activity for without returning a conversation is listed with its figures not determined. Totals per channel and the Excel sheet come from the same Campaign Tracking report with the same company, emirate, department and dates. Campaign creation and modification dates are never used. The report's 186-day range limit applies. It loads after the page.

### Not included, and not verified

* The Excel export has sheets for Departments, Tickets by Source, Closed By, Employee Closures and Campaigns.
* No statistic has been checked against Production data.
* The new queries are tested on SQLite only. The SQL Server tests were skipped.
* Campaign figures in tests come from stubbed Genesys data.
* Query performance on Production volumes is unmeasured. Closure attribution reads `AuditEntries` by entity; see `Optional_TigerCS_PROD_AuditEntries_EntityIndex.sql`.
