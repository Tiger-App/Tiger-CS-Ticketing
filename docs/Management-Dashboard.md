# Management Dashboard and ticket company

A standalone `/ManagementDashboard` page (the operational `/Dashboard` and Collections Campaigns are untouched) summarising tickets per company and department. **Hirmas (Dubai) and Sabeel (Sharjah) are separate companies.**

## Who can use it

CS Manager, General Manager, Chairman/CEO and System Administrator (the existing role names; System Administrator through the ADR-0024 override). Role-only: a per-user permission grant (for example `Reports.View`) never opens it.
Enforced on the API (`ManagementDashboard` policy on `api/management-dashboard/*`), again inside `ManagementDashboardAppService`, and on the Web (`/ManagementDashboard` folder policy). The navigation item is hidden from everyone else. The Excel export and the ticket drill-downs read through the same authorized API calls.

## Companies and departments (configuration)

The companies are the `CampaignCompanies` rows; `CompanyDepartments` says which departments each is reported through. Nothing is hardcoded in the dashboard. A ticket is placed by its **current department** and, for a shared department, by the company recorded on it (`Tickets.Company`, set from the Leasing Location).

Initial configuration (only for departments that exist):

| Company | Departments | Condition |
|---|---|---|
| Tiger Properties | CS, COL, REG, HO, CC, ACC | every ticket in the department |
| Tasleeh | FM | every ticket in the department |
| Sabeel (Sharjah) | LCS | the ticket's recorded company is Sabeel |
| Hirmas (Dubai) | LCS | the ticket's recorded company is Hirmas |
| Unclassified | - | anything else, including an LCS ticket with neither company recorded |

A company is never guessed. To add a department to a company, insert a `CompanyDepartments` row (`RequiresTicketCompany = 0` for a department that belongs to that company alone). There is no admin screen for this.

### Open items: needs a business decision

* **Customer Services for Hirmas and Sabeel.** The structure is a Leasing department and a Customer Services department for each. Only one leasing department (`LCS`) exists, and `CS` reports under Tiger Properties. Which departments are these? Either name existing ones or approve creating them.
* **Creating them changes workflows**, none of which is done here: categories and request types, default classification, queue and Genesys mappings, user memberships, and the Leasing Location rule, which is tied to the code `LCS` (`TicketCompanyRules.LeasingDepartmentCode`).
* **Historical LCS tickets** with no company show as Unclassified. `Set Leasing Location` can classify open ones; it refuses closed ones. Nothing is backfilled.
* **Transfers into LCS** keep the company the ticket already has (for example Tiger Properties), so it shows as Unclassified. Asking for the location on transfer would be a workflow change.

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
| any other department | Unclassified (never guessed) |

* **Creation** (manual wizard, `POST /api/tickets`, Genesys, Queueing): `CreateTicketRequestDto.LeasingLocation`. Mandatory for people and the API when the ticket is for Leasing (422 `leasing-location-required` / `-invalid`), rejected for other departments. Automated intake may omit it: the ticket is created without a company; an automated Leasing ticket with no usable location also takes the default (General) classification so it waits in the reclassification flow.
* **The wizard** shows the Leasing Location select only for Leasing Customer Services (required, server re-validated) and a read-only Company field. Ticket Details shows the company read-only.
* **Classification** (`POST /api/tickets/{id}/classification`, optional `leasingLocation`): a ticket with no company gets the company of the department it ends up in; one that ends in Leasing needs the location. A company already assigned is never changed.
* **Manual option** (`POST /api/tickets/{id}/leasing-location`): CS Supervisor, CS Manager, General Manager, System Administrator, or a Department Head of the ticket's department. Sets Unclassified/Sabeel/Hirmas only (never Tiger Properties or Tasleeh); audited as `SetLeasingLocation`.
* **Transfers** never touch `Company`. **Historical tickets**: the migration backfills by *originating* department code (CS/COL → 1, FM → 2); Leasing and every other department stay NULL.

## Layout (executive redesign)

> Written before the Sabeel / Hirmas split: read "three group cards" as one card per company.

UI only: no calculation, classification, authorization, filter, export or drill-down changed, and there is no migration. Styles are scoped to `.mgmt-page` / `.mgmt-exec` in `site.css`; the operational Dashboard and Collections are untouched.

* Compact header: title, period, From / To / Apply (Clear) and Export Excel on one row.
* An overall KPI strip splits **Selected period** (Tickets Received, Tickets Closed, SLA Compliance with a bar, Average Review Score, and the Human / AI closure split) from **Current backlog** (Open Tickets, SLA Breached - not limited to the period).
* Three group cards side by side (one accent each: gold, teal, indigo - never a status colour; originally four cards in a 2 x 2 grid, since reduced to three): Received / Closed | Open / SLA Breached, an SLA Compliance bar, gold horizontal stars with the score out of 5, and one row of Closed by Human Agent / AI Agent (count and share). **View Details** opens the company dashboard.
* **N/A** (never 0% or 0.0) when no SLA was evaluated or no review is eligible. SLA Breached is green at 0 and red above 0.
* Closed can exceed Received because Closed counts every ticket closed in the period, including ones received earlier; an info marker appears on Closed when that happens and the legend explains it.
* Unclassified (no configured company, including a Leasing ticket with neither company recorded) is a compact warning with its count, its share of tickets received and a Review tickets action (a calm green line at 0).
* The stars were stacked vertically because their styles lived only under `.dashboard-workspace`; they are now styled for the Management pages.
* Screenshots: `docs/images/management-dashboard-redesign/`. It fits 1920x1080 and 1440x900 without scrolling.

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

Only Management Dashboard roles can use the page. They read every department's tickets, as before. The campaign section additionally needs `CampaignTracking.View` and applies Campaign Tracking's own company isolation.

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

### Latest Campaign Summary

The latest UAE day with recorded conversations per company and channel, read from the Campaign Tracking report. Campaign creation and modification dates are never used. The report's 186-day range limit applies. It loads after the page.

### Not included, and not verified

* The Excel export has sheets for Departments, Tickets by Source, Closed By, Employee Closures and Latest Campaigns.
* No statistic has been checked against Production data.
* The new queries are tested on SQLite only. The SQL Server tests were skipped.
* Campaign figures in tests come from stubbed Genesys data.
* Query performance on Production volumes is unmeasured. Closure attribution reads `AuditEntries` by entity; see `Optional_TigerCS_PROD_AuditEntries_EntityIndex.sql`.
