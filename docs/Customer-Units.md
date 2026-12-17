# Customer Units

`/Customers/Units` lists every CRM customer with a unit, **whatever the CRM lead status** (Approved, Approved with Accounting Admin, Contract, Sold, Cancelled, …), one row per customer-unit relationship, whether or not the customer has ever had a ticket.

## Status handling
* The **Status** column shows the CRM status name exactly as CRM sends it (`leadStatusName`). Nothing is remapped to "Booked"/"Sold"; if CRM sends an id with no name the page shows `Status {id}`.
* The **Status** dropdown is built from the statuses present in the snapshot (`GET /api/customer-units/statuses`, id + CRM name). Default: **All Statuses** (no status filter).
* Eligibility is independent of Collections: a relationship is stored if it has a CRM customer, a CRM unit with a number, and (by default) is a buyer relation (`customerType = 1`; `CustomerUnits:CrmSync:BuyerCustomerType = null` keeps every relation type). **The lead status is never a reason to exclude.** `CrmSaleEligibility`, `CollectionsSource:CrmOwners:*` and the Collections snapshot are untouched.
* One row per CRM lead (customer, unit, lead): a customer with a Contract and a Sold lead of one unit shows both. No collapsing.

## Data source: a separate snapshot
* `CustomerUnitsRefreshService` pages `GET /TicketingSystem/GetUnitOwners?page=&pageSize=&includeAllStatuses=true` (header `X-SECRET-KEY`, same auth/paging as today) and stores it in its own tables (`dbo.CustomerUnitsState`, `dbo.CustomerUnitRelation`, migration **V016**). Recurring job `customer-units-refresh` (`CustomerUnits:CrmSync:RefreshCron`, default `30 * * * *`) plus an optional run at start-up. One request per page; never a per-customer CRM call.
* The Collections owner refresh keeps calling the endpoint **without** the parameter; `CrmUnitOwnersHttpGateway.GetPageAsync` builds the same URL as before.
* **Dependency: CRM must support `includeAllStatuses=true`.** It is not assumed: CRM must echo `"includeAllStatuses": true` in the response, and a page without that echo is **refused** (nothing published, previous data kept, failure recorded as `SyncFailed`). The exact CRM change is in `docs/Customer-Units-CRM-Change-Request.md`.
* Until CRM ships it, the page shows `NotLoaded`/`SyncFailed` honestly — it never falls back to the Sold/Contract feed.

## Configuration (`CustomerUnits:CrmSync`)
`Enabled` (default **false**), `RefreshCron`, `RefreshOnStartup` (true), `PageSize` (1000), `MaxPages` (500), `MaxAgeMinutes` (360, older = `Stale`), `BuyerCustomerType` (1; null = all). Needs `Crm:BaseUrl` / `Crm:SecretKey` as the Collections refresh does.

## API (Customers.View)
| | |
|---|---|
| `GET /api/customer-units?projectId=&unit=&phone=&leadStatus=&page=1` | one page (fixed 50 rows) → `{ items[{crmCustomerId, customerKey, customerName, phoneNumber, projectId, projectName, unitId, unitNumber, unitCode, leadId, leadStatus, status}], totalCount, page, pageSize, data{status, lastSuccessUtc, message} }`. `leadStatus` omitted = all statuses |
| `GET /api/customer-units/projects` | `{ projects[{projectId, name}], data }` |
| `GET /api/customer-units/statuses` | `{ statuses[{leadStatus, name}], data }` |

Filters combine with AND. `unit` matches a unit number or a unit code in any written form (`2219`, `TP136-2219`, `136-2219`). `phone` is read with the application's single phone normaliser (`+971 50 123 4567`, `00971501234567`, `0501234567` are one number, exact match); a partial number of 4+ digits (`050123`) matches by digits. A page past the end returns the last page.

`data.status`: `Ready`, `Stale`, `SyncFailed` (last refresh failed, previous complete data shown), `NotConfigured` (`CustomerUnits:CrmSync:Enabled` off), `NotLoaded`, `Unavailable`. An unreadable or never-loaded snapshot is never rendered as "no results".

## Customer Details
The customer name links to the existing `/Customers/crm%3A{CrmCustomerId}`. For a CRM customer **with no ticket**, `CustomerDirectoryAppService.GetProfileAsync` builds the profile from the Customer Units snapshot (name, phone, every unit; no tickets/interactions). Customers with tickets are unchanged. Identity is the CRM customer id only — never a phone. `Customers.View` is the only permission needed to open it.

Known limitations: (1) *Edit Customer* values for a no-ticket customer are saved under `crm:{id}` but not overlaid on the snapshot-built profile; (2) the no-ticket fallback is also what Documents/Payments/History use as their visibility check, so those become reachable for any CRM customer in the snapshot to users with the respective permission.

## Database — migration required
`database/collections-receivables/V016__create_customer_units_snapshot.sql` (additive, idempotent; needs V010 for `fn_CollectionsUnitKey`). Rollback: drop `usp_CustomerUnits_*`, `dbo.CustomerUnitRelation`, `dbo.CustomerUnitsState`; nothing else references them.

## Verification (UAT, real CRM)
1. CRM deploys the change request; 2. run V016; 3. set `CustomerUnits:CrmSync:Enabled=true`, wait for/trigger `customer-units-refresh`; 4. run `database/collections-receivables/tools/verify_customer_units.sql` — expects lead **307307**, project **Lily Tower (136)**, unit **2219**, status **Approved with Accounting Admin**, and the Collections owner counts unchanged; 5. search Project = Lily Tower, Unit = 2219 on the page.
