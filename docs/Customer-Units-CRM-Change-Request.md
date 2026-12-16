# CRM change request — `GetUnitOwners?includeAllStatuses=true`

Needed by Customer Units (TigerCS). TigerCS does **not** assume CRM already supports this; until it does, the Customer Units snapshot refuses to load.

## Endpoint
Existing: `GET /TicketingSystem/GetUnitOwners?page={n}&pageSize={n}` with header `X-SECRET-KEY` (contract: `docs/Collections/CRM-GetUnitOwners-Contract.md`).

## Required change
Add an optional query parameter **`includeAllStatuses`** (bool, default `false`).

1. **Absent / `false` → behaviour must be byte-for-byte unchanged**: buyer leads with status Sold (8) / Contract (9) only, cancelled excluded. Collections depends on this; do not change status definitions.
2. **`true` →** drop the status restriction: return every lead–customer–unit relation whatever `tblLeads.Status` (Approved, **Approved with Accounting Admin**, Contract, Sold, Cancelled, …).
   * Each owner item carries the **actual** status: `leadStatus` (the numeric id) and `leadStatusName` (the CRM display name, e.g. `"Approved with Accounting Admin"`). No remapping.
   * Same item shape as today: `leadId, leadStatus, leadStatusName, customerType, customerId, fullNameEnglish, fullNameArabic, mobileNumber, email, unitId, unitNumber, projectId, projectCode, projectName`.
   * Same paging (`page` 1-based, `pageSize`), a **stable order** (e.g. `ORDER BY LeadID, CustomerID, UnitID`) so pages never overlap/skip, same `total`, same `X-SECRET-KEY` authentication and 401 behaviour.
3. **Echo the flag**: the response body must contain `"includeAllStatuses": true` when the parameter was honoured (omit or `false` otherwise). TigerCS refuses any page without this echo, so an un-upgraded CRM can never be mistaken for the full feed.

## Response example (`includeAllStatuses=true`)
```json
{ "success": true, "total": 1, "includeAllStatuses": true,
  "owners": [ { "leadId": 307307, "leadStatus": <id>, "leadStatusName": "Approved with Accounting Admin",
                "customerType": 1, "customerId": <id>, "fullNameEnglish": "…", "mobileNumber": "…",
                "unitId": <id>, "unitNumber": "2219", "projectId": 136, "projectCode": "…", "projectName": "Lily Tower" } ] }
```

## Acceptance
* Without the parameter: identical output to today (diff a full run).
* With it: lead **307307** (Lily Tower, project 136, unit **2219**, status *Approved with Accounting Admin*) is present, together with Cancelled and Approved leads.
* Row count with the flag ≥ without it, and the Sold/Contract subset equals the old feed.
