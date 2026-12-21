# Customer Units

`/Customers/Units` lists every CRM customer with a **Sold** or **Contract** unit, one row per customer-unit relationship, whether or not the customer has ever had a ticket.

## Data source and status mapping
* Source: the existing local CRM owner snapshot (`dbo.CollectionsCrmUnitOwner`, current run), loaded by the existing hourly `collections-crm-owners-refresh` job from `GET /TicketingSystem/GetUnitOwners`. **No second synchronisation, no per-customer CRM call, no new table.**
* CRM `LeadStatus` (confirmed by the CRM owners, `docs/Collections/CRM-GetUnitOwners-Contract.md`): **Sold = 8**, **Contract = 9**, Approved = 4, Cancelled = 6.
* The page shows CRM's own names, no remapping: **Sold** for 8 and **Contract** for 9. Final product decision: only these two statuses are included; the Status filter is All / Sold / Contract, and "All" means 8 and 9 only. No `includeAllStatuses`, no separate table or synchronisation.
* The refresh keeps only buyer relations (`customerType = 1`) whose status is Sold or Contract and never a cancelled lead (`CrmSaleEligibility`); the page query additionally restricts to `LeadStatus IN (8, 9)`. Approved, Cancelled, Reserved and every other status never appear.
* One row per (CRM customer, CRM unit). A customer holding both a Sold and a Contract lead of one unit is one **Sold** row.

The list is ordered by project id **descending** (newest project first), then unit code, customer name and customer id. The Project dropdown stays alphabetical.

## Access (`CustomerUnits.View`)
The page and both endpoints need the dedicated permission **`CustomerUnits.View`** ("View customer units", Customers module) in addition to `Customers.View`. It is enforced on its own terms: held by **CS Agent and CS Supervisor (Call Center), CS Manager and System Administrator** by role; anyone else (for example **Collections** staff) gets it only by an explicit grant; an explicit denial always refuses, whatever the role.

**Grant / remove:** Administration → Users → *Manage Permissions* for the employee → Customers → *View customer units* (Grant / Deny / Inherit). No migration: only overrides are stored. The navigation item is hidden and `/Customers/Units` answers Access Denied for anyone without it. Opening a customer from the list still needs `Customers.View`.

## API (CustomerUnits.View + Customers.View)
| | |
|---|---|
| `GET /api/customer-units?projectId=&unit=&phone=&status=All\|Sold\|Contract&page=1` | one page (fixed 50 rows) → `{ items[{crmCustomerId, customerKey, customerName, phoneNumber, projectId, projectName, unitId, unitNumber, unitCode, status}], totalCount, page, pageSize, data{status, lastSuccessUtc, message} }` |
| `GET /api/customer-units/projects` | `{ projects[{projectId, name}], data }` for the dropdown |

Filters combine with AND and are all applied by SQL Server **before** the 50-row page is cut (`CustomerUnitsSqlFilter` builds the WHERE; the snapshot is never loaded into memory). Eligibility stays fixed at CRM Sold (8) / Contract (9), whatever the filters say.
* `unit` — **contains**, case-insensitive, on the unit number **or** the unit code (`210` finds `210-A`, `210-B`, `2101`, `1210`; `tp140-210` finds by code). The term is trimmed and inner white space collapsed; `%`, `_`, `[` and `\` are searched literally.
* `phone` — **contains** on the digits of the normalised (E.164) stored phone, in any written form: `+971 50 111`, `00971 50 111`, `050 111`, `50111` all find +971501110001. A leading `00` / `0` is dropped (the stored number has neither). Fewer than four typed digits match nothing (too broad).
* `projectId` and `status` are kept as selected. A page past the end returns the last page.

`data.status`: `Ready`, `Stale` (older than `CollectionsSource:CrmOwners:MaxAgeMinutes`, rows shown with a warning), `SyncFailed` (last refresh failed, previous complete data shown), `NotConfigured` (`CollectionsSource:CrmOwners:Enabled` is off), `NotLoaded`, `Unavailable` (the local copy could not be read). The page shows each honestly; an unreadable or never-loaded snapshot is never rendered as "no results".

## Customer Details
The customer name links to the existing route `/Customers/crm%3A{CrmCustomerId}`. The profile for a CRM customer **with no ticket** is served by `CustomerDirectoryAppService.GetProfileAsync`: when the ticket-derived read finds nothing for a `crm:{id}` key, the same CRM snapshot supplies name, phone and every unit (no tickets, no interactions). Customers with tickets are served exactly as before. Identity is the CRM customer id only — never a phone. Payments, Documents, Change History and the existing edit flows key on `crm:{id}` and work unchanged under their own permissions; `Customers.View` is the permission needed to open that profile (the list itself needs `CustomerUnits.View`).

Known limitation: for a no-ticket customer, values saved through *Edit Customer* are stored under `crm:{id}` and audited as usual but the snapshot-built profile does not overlay them; they appear once the customer has a ticket.

## Database
**No migration.** The page reads existing V010/V012 objects only (inline, parameterised SQL).
