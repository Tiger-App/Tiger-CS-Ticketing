# Management Dashboard and ticket company

A standalone `/ManagementDashboard` page (the operational `/Dashboard` and Collections Campaigns are untouched) summarising tickets by three reporting groups: **Tiger Properties**, **Tasleeh** and **Leasing (Sabeel & Hermas)**.

## Who can use it

CS Manager, General Manager, Chairman/CEO and System Administrator (the existing role names; System Administrator through the ADR-0024 override). Role-only: a per-user permission grant (for example `Reports.View`) never opens it.
Enforced on the API (`ManagementDashboard` policy on `api/management-dashboard/*`), again inside `ManagementDashboardAppService`, and on the Web (`/ManagementDashboard` folder policy). The navigation item is hidden from everyone else. The Excel export and the ticket drill-downs read through the same authorized API calls.

## Reporting groups (what the dashboard shows)

Sabeel and Hermas cannot yet be separated reliably, so the dashboard has **three** cards and no Sabeel, Hermas or Pending Location card:

| Group (key) | Tickets |
|---|---|
| Tiger Properties (`TigerProperties`) | CS and COL tickets (saved company Tiger Properties) |
| Tasleeh (`Tasleeh`) | FM tickets (saved company Tasleeh) |
| Leasing (Sabeel & Hermas) (`Leasing`) | **every LCS ticket**, historical and new |
| Unclassified (`Unclassified`) | a department with no group only - **never an LCS ticket** |

A ticket is Leasing when its saved company is Sabeel or Hermas, **or** it originated in Leasing Customer Services (`LCS`), **or** it has no company and currently sits in LCS - whatever its saved company or Leasing Location (a missing location, a historical ticket, a "pending location" ticket). Otherwise Tiger Properties / Tasleeh follow the saved company. **A ticket with no saved company** (created by a build that did not write the column, or one that began in a department with no company such as the Call Center and was then routed on) is resolved by its department: the originating department if it is CS / COL (Tiger Properties) or FM (Tasleeh), else the current department by the same codes. Only a ticket that never touched CS, COL, FM or LCS stays Unclassified. A department transfer still never moves a ticket between companies (a CS ticket later transferred to LCS stays Tiger Properties).

The grouping is **derived at read time** (`ManagementGroupRules`, mirrored in SQL by `ManagementGrouping.InGroup`): nothing new is stored, **no migration**, and `Tickets.Company` / the Leasing Location are untouched for a future Sabeel / Hermas split. No historical Leasing ticket needs to be classified by hand. The same grouping drives every KPI, the overall row, SLA Compliance, the company detail (`/ManagementDashboard/Company/Leasing`), the drill-downs (`company=Leasing`) and the Excel export (rows: the three groups, Unclassified, All Companies), so All Companies = the three groups + Unclassified for every figure. `Sabeel` / `Hermas` are no longer valid company keys (422 / not found).

## Company classification (persisted data, unchanged)

Persisted on the ticket as `Tickets.Company` (`tinyint NULL`: 1 Tiger Properties, 2 Tasleeh, 3 Sabeel, 4 Hermas, NULL Unclassified). Rules live in `TicketCompanyRules`; no CRM project, property or residence data is used.

| Department (code) | Company |
|---|---|
| Customer Service (`CS`), Collections (`COL`) | Tiger Properties |
| Facilities Management (`FM`) | Tasleeh |
| Leasing Customer Services (`LCS`) | Leasing Location **Sharjah → Sabeel**, **Dubai → Hermas** |
| any other department | Unclassified (never guessed) |

* **Creation** (manual wizard, `POST /api/tickets`, Genesys, Queueing): `CreateTicketRequestDto.LeasingLocation`. Mandatory for people and the API when the ticket is for Leasing (422 `leasing-location-required` / `-invalid`), rejected for other departments. Automated intake may omit it: the ticket is created without a company; an automated Leasing ticket with no usable location also takes the default (General) classification so it waits in the reclassification flow.
* **The wizard** shows the Leasing Location select only for Leasing Customer Services (required, server re-validated) and a read-only Company field. Ticket Details shows the company read-only.
* **Classification** (`POST /api/tickets/{id}/classification`, optional `leasingLocation`): a ticket with no company gets the company of the department it ends up in; one that ends in Leasing needs the location. A company already assigned is never changed.
* **Manual option** (`POST /api/tickets/{id}/leasing-location`): CS Supervisor, CS Manager, General Manager, System Administrator, or a Department Head of the ticket's department. Sets Unclassified/Sabeel/Hermas only (never Tiger Properties or Tasleeh); audited as `SetLeasingLocation`.
* **Transfers** never touch `Company`. **Historical tickets**: the migration backfills by *originating* department code (CS/COL → 1, FM → 2); Leasing and every other department stay NULL.

## Layout (executive redesign)

UI only: no calculation, classification, authorization, filter, export or drill-down changed, and there is no migration. Styles are scoped to `.mgmt-page` / `.mgmt-exec` in `site.css`; the operational Dashboard and Collections are untouched.

* Compact header: title, period, From / To / Apply (Clear) and Export Excel on one row.
* An overall KPI strip splits **Selected period** (Tickets Received, Tickets Closed, SLA Compliance with a bar, Average Review Score, and the Human / AI closure split) from **Current backlog** (Open Tickets, SLA Breached - not limited to the period).
* Three group cards side by side (one accent each: gold, teal, indigo - never a status colour; originally four cards in a 2 x 2 grid, since reduced to three): Received / Closed | Open / SLA Breached, an SLA Compliance bar, gold horizontal stars with the score out of 5, and one row of Closed by Human Agent / AI Agent (count and share). **View Details** opens the company dashboard.
* **N/A** (never 0% or 0.0) when no SLA was evaluated or no review is eligible. SLA Breached is green at 0 and red above 0.
* Closed can exceed Received because Closed counts every ticket closed in the period, including ones received earlier; an info marker appears on Closed when that happens and the legend explains it.
* Unclassified (a department with no group; never Leasing) is a compact warning with its count, its share of tickets received and a Review tickets action (a calm green line at 0).
* The stars were stacked vertically because their styles lived only under `.dashboard-workspace`; they are now styled for the Management pages.
* Screenshots: `docs/images/management-dashboard-redesign/`. It fits 1920x1080 and 1440x900 without scrolling.

## Figures (same definitions as the operational Dashboard)

Total = created in the UAE date range; Open and SLA Breached = the current active backlog; Closed, Closed by Human/AI and Average Review Score = the closure KPIs over the latest-closure date in the range; SLA Compliance is the **Team Performance report's calculation**, not a new one: Met / (Met + breach events) x 100 over the finalized SLA clock cycles (First Response and Resolution) whose event falls in the date range, from the report's own event source (`TeamPerformanceAppService.GetReportedSlaFactsAsync` -> `GetSlaEventsAsync`) and over the employees the report lists (active, never a service identity). Pending clocks are not evaluated. Each fact is grouped by the ticket's reporting group, so the groups plus Unclassified add up to the report's totals row, event for event (tested). Hover the figure to see Met x of y evaluated.

## Deploying

`Deploy_TigerCS_PROD_AddTicketCompany.sql` (dry run by default) adds the column/index and the backfill; run it before the new API/Web build. EF script: `AddTicketCompany.sql`.

## Unclassified investigation and corrective backfill (Dec 2026)

* **Cause 1 - rule gap (fixed in code).** `Tickets.Company` is written only at creation or classification. A ticket that began in a department with no company (Call Center `CC`, Registration, ...) and was routed to CS / COL / FM kept `NULL`, and a ticket created by an older build (column present, never written) did too. The drill-down shows the *current* department, so these looked like "known department, still Unclassified". The grouping rule now resolves them from the originating, then current, department (see above); the dashboard, company detail, drill-downs and Excel export share that one rule.
* **Cause 2 - build in production (to confirm).** Run `Diagnose_TigerCS_PROD_UnclassifiedCompany_ReadOnly.sql`: if no ticket created after 2026-12-05 06:37 UTC has a Company, production is still on a build that does not write it - deploy the current Api/Web build.
* **Creation paths.** Manual, API, Genesys and Queueing all create through `TicketCreationAppService` (the only `Ticket.Create*` call site), which decides the company from the creation department; automated Leasing intake without a location is created without one (reported as Leasing). Classification fills a missing company. Plain department transfers never write it, which is why the reporting fallback exists.
* **Backfill.** `Backfill_TigerCS_PROD_TicketCompany_FromDepartment.sql` (dry run by default, guarded to PROD, idempotent) fills only `Company IS NULL` tickets with the same rule, never touches existing values, and never writes Leasing tickets. Not executed by Claude.
