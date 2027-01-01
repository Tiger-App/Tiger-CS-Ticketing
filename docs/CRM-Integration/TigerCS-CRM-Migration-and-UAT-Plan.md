# TigerCS – CRM Migration, Cutover and UAT Plan

| | |
|---|---|
| **Basis** | TigerCS `main` @ `2949f97e6ce1176b66bdfb326e8a9ff39df94ed7` (2026-12-09). Static review; nothing was executed against any CRM, no data was changed. |
| **Companion documents** | `TigerCS-CRM-Current-Integration.md`, `TigerCS-CRM-API-Contracts.md`, `New-CRM-Integration-Requirements.md` |
| **Marking** | **[Requires Confirmation]** = cannot be proven from the repository. This plan is a **proposal**; no step in it has been performed. |

---

## 1. Recommended approach in one page

1. **Preferred path (config-only cutover):** the new CRM re-implements the five legacy `TicketingSystem/*` routes with the same shapes, the same `X-SECRET-KEY` header, and **keeps every legacy identifier**. TigerCS then changes only `Crm__BaseUrl` and `Crm__SecretKey`.
2. **Fallback path (adapter):** if the new CRM has its own API, build a thin **CRM Compatibility Adapter** (a small service owned by the CRM or integration team) that exposes the legacy contract in front of the new CRM and translates identifiers. TigerCS stays unchanged. This is preferred over changing four TigerCS gateways.
3. **Last resort (TigerCS code change):** replace the HTTP gateway implementations behind the existing ports (`ICrmBuyerLookupGateway`, `ICrmUnitDetailsGateway`, `ICrmDocumentGateway`, `ICrmUnitOwnersGateway`) and run a one-time identifier remap. Highest effort and risk.
4. Whatever the path: **no cutover without** a signed identifier decision, contract tests green, a UAT sign-off and a rehearsed rollback.

---

## 2. Proposed target architecture

```mermaid
flowchart TB
  subgraph TigerCS["TigerCS (unchanged in config-only path)"]
    API["TigerCS.Api"]
    GWY["CRM gateways (Crm:BaseUrl + X-SECRET-KEY)"]
    DB[("TigerCS DB: stores CRM ids")]
    BG["Collections owner refresh job"]
  end
  subgraph Option_A["Option A - new CRM serves legacy contract"]
    NEW1["New CRM /TicketingSystem/* (legacy shapes, legacy ids)"]
  end
  subgraph Option_B["Option B - adapter"]
    AD["Compatibility Adapter (legacy contract, id crosswalk)"]
    NEW2["New CRM native API"]
    XW[("Id crosswalk legacy to new")]
    AD --> NEW2
    AD --- XW
  end
  API --> GWY
  BG --> GWY
  GWY -- "HTTPS, X-SECRET-KEY" --> NEW1
  GWY -. "alternative" .-> AD
  API --> DB
  OLD["Legacy CRM (kept read-only during rollback window)"]
  GWY -. "rollback: change Crm__BaseUrl" .-> OLD
  GN["Genesys via TigerGroupWeb"] --> API
  WEB["TigerCS.Web"] --> API
```

**Boundaries and ownership.** New CRM owns customers, leads, units, projects, sales and documents (as today). TigerCS owns tickets, interactions, verification, OTP, delivery requests and Collections state, and holds CRM ids as opaque references. PACT, Tasleeh, SMS, SMTP and Genesys outbound are untouched.

---

## 3. Historical data and identifier mapping

### 3.1 Where CRM identifiers live in TigerCS (summary; full table in Current-Integration §10)

| Store | Identifiers | Behaviour when the id no longer matches |
|---|---|---|
| `Tickets.CrmBuyerCustomerId/LeadId/UnitId/ProjectId` + 3 name snapshots | all history | `GET /api/tickets/{id}/customer-profile` does a **live** lookup and requires `Customer.CustomerId == ticket.CrmBuyerCustomerId`; a mismatch returns status `NotFoundInCrm` (`CustomerProfileAppService.cs:139-147`). Every historical ticket would lose its live profile. Collections ticket-transfer and tower routing (`CrmBuyerProjectId`) break similarly. Ticket display (snapshots) is unaffected. |
| `CustomerProfileOverrides.CustomerKey = crm:{customerId}` (unique) | manual profile edits | New id ⇒ a **second, empty profile** is created; old edits orphaned ⇒ **duplicate customers** in the directory |
| Customer directory (built from persisted tickets) | `crm:{id}` | Old and new ids appear as two customers |
| `VerificationSessions`, `CustomerOtpChallenges` | `CrmBuyerCustomerId/LeadId`, `CrmCustomerId/LeadId` | Short-lived (OTP 10 min, session 30 min); drain before cutover |
| `CrmDocumentDeliveryRequests` | `CrmCustomerId`, `CrmLeadId`, `CrmRecordId` | Audit continuity lost; the 15-minute duplicate-suppression window could not match old rows (harmless after 15 min) |
| `UnitReferences.CrmUnitId` (**unique**), `ContactReferences.CrmContactId` (**unique**, `{customerId}-{unitId}`) | cache for sessions | **Id reuse for a different entity** raises a cache conflict (`BuyerCacheConflictException` ⇒ `CRM_INVALID_RESPONSE`) or, worse, silently links the wrong person |
| `TicketCollectionsUnits.UnitRef = crm:{unitId}` | routing | wrong/missing tower resolution |
| `CollectionsCrmProjectMap(CrmProjectId→ProjectCode)` and evidence | manually verified mappings | If project ids change **all verified mappings are invalid** ⇒ units fall to `NoProjectCode`/`ProjectMappingMissing` until re-verified |
| `CollectionsCrmUnitOwner` / `CollectionsCrmOwnerState` | owner copy | **Self-heals** at the next successful refresh (replaced under a new `RunId`) |
| `CollectionsReminders.CrmCustomerId` (bigint) | reminder history | taken from the financial source, not CRM **[Requires Confirmation]** that its id domain equals the CRM `customerId` |
| Genesys conversations (outside TigerCS) | `crm:{customerId}`, `unitId`, `leadId`, `crmUnitId`, `recordId` | in-flight bot journeys using old ids fail ownership checks |

There is **no foreign key** to any CRM table, which makes remapping mechanically possible but means nothing enforces consistency.

### 3.2 What happens if the new CRM generates different identifiers

| Case | Consequence | Severity |
|---|---|---|
| New CRM returns **new ids only**, same people/units | Historical tickets lose live profile (`NotFoundInCrm`), duplicate customer profiles, broken document audit joins, project map invalid, Collections routing gaps, Genesys journeys in flight fail | **High** |
| New CRM **reuses old numeric ids for different entities** | Wrong customer shown on old tickets; cache conflicts; potential **mis-delivery of documents/OTP to the wrong person** | **Critical** (must be prevented) |
| New CRM returns new ids **plus** legacy ids (`legacyCustomerId` …) | Safe if an adapter returns the legacy id in the legacy fields | Low |

### 3.3 Recommendations (no duplicates, history preserved)

1. **Preserve ids** (preferred): import legacy ids as the external keys of the new CRM and return them in `customerId`, `leadId`, `unitId`, `projectId`, `attachmentId`. Reserve the legacy id ranges so new records never collide.
2. If impossible, require the CRM team to deliver an **immutable crosswalk** per entity: `(entity, legacyId, newId, validFrom, mergedInto?)`, loaded into the adapter. TigerCS continues to see only legacy ids for old entities; new customers get ids from a **non-overlapping** range; the adapter translates both ways. This keeps TigerCS data untouched.
3. Only if neither is possible, plan a **one-time scripted remap in TigerCS** (a reviewed change, run in a maintenance window) of the columns in §3.1, driven by the crosswalk, with: full backup, a dry-run report (rows affected per table, unmatched ids), idempotent re-runnable steps, and a reconciliation query after. (**Not created here** — this task does not create migrations.)
4. **Duplicates:** before cutover run a CRM-side duplicate report (same phone ⇒ different customers; same person ⇒ several customer ids) — TigerCS treats multiple customers on one phone as *ambiguous* and refuses to choose. Merged customers must expose the surviving id and a `mergedInto` crosswalk entry.
5. **Audit history:** never delete or rewrite `AuditEntry` rows; retain legacy ids; record the crosswalk version used at cutover in the change record.
6. **Documents:** attachment ids must remain stable per (customer, lead, type); TigerCS refuses any listing that does not echo the requested customer/lead, so re-keyed documents cannot leak across customers.
7. **Collections:** keep a copy of `CollectionsCrmProjectMap` before cutover; after cutover run `database/collections-receivables/tools/review_crm_project_map.sql` (read-only unless `@Apply=1`) to confirm that every project still maps to its PACT tower code.

---

## 4. Required changes before switching CRM

| # | Change | Owner | Config-only path | Adapter path | Code path |
|---|---|---|---|---|---|
| 1 | Decide and record id strategy (§3.3) | CRM + TigerCS leads | required | required | required |
| 2 | Issue new `Crm__SecretKey` per environment (do not reuse the legacy secret) | CRM / Ops | required | required (to adapter) | required |
| 3 | Set `Crm__BaseUrl` (host root or trailing `/`), TLS trust, firewall allow-list for TigerCS API hosts and the host running Hangfire | Ops | required | required | required |
| 4 | Update `Crm__DocumentFileHosts__*` if layouts live on a different storage host | Ops | maybe | maybe | maybe |
| 5 | Replace/decide `ConnectionStrings__CrmDatabase` (only if `ApplyLegacyExclusions=true`) | Collections owner | maybe | maybe | maybe |
| 6 | Confirm lead-status enum and eligibility; align `CollectionsSource:CrmOwners:EligibleLeadStatuses` if numbers differ | Business + CRM | required | required | required |
| 7 | Add HTTP gateway/adapter code | Dev | — | adapter only | required |
| 8 | Fix latent base-URL path handling (add trailing-slash guard like PACT's `ResolveBaseAddress`) if the base URL carries a path | Dev | only if path used | only if path used | required |
| 9 | Decide on `CrmDocuments:Enabled`, `Genesys:Enabled`, `CollectionsSource:CrmOwners:Enabled`, `BackgroundJobs:Enabled` for the target environment (**all default off/limited in Production**) | Product + Ops | required | required | required |
| 10 | Remove "published/unpublished" ambiguity for `GetUnitOwners`/`GetUnitDetails` (§ Requirements Q6) | CRM | required | required | required |
| 11 | Freeze Collections project-map edits during cutover | Collections | required | required | required |

---

## 5. Authentication and connectivity requirements

* Same header-based shared secret (`X-SECRET-KEY`) unless TigerCS code changes; 401 JSON for failures (never redirects or HTML).
* HTTPS with a certificate valid for the configured host name; no client-certificate requirement today.
* Network paths required: TigerCS API servers → new CRM (all routes); the **server running Hangfire** (Collections owner refresh) → new CRM; optionally TigerCS → CRMDB (SQL, only if A6 is active).
* Secrets only via `Crm__SecretKey` environment variable or user-secrets; never committed. Rotation procedure documented and rehearsed.
* No inbound connections from CRM to TigerCS exist or are needed.

---

## 6. Contract compatibility testing

Existing automated tests already pin the contracts and should be re-run **against a stub of the new CRM** and then against the real UAT CRM:

| Test group (`src/TigerCS.Tests/...`) | Purpose |
|---|---|
| `CustomerVerification/Services/CrmBuyerHttpGatewayTests.cs`, `CrmContractSamplesTests.cs`, `CrmLookupFailureKindTests.cs`, `CrmGatewaySafetyTests.cs`, `CrmProviderRegistrationTests.cs` | buyer lookup parse + failure mapping, JSON samples in `docs/Genesys/crm-contracts` |
| `CustomerVerification/Services/CrmUnitDetailsHttpGatewayTests.cs` | unit details parsing, date and sale rules |
| `CrmDocuments/CrmDocumentHttpGatewayTests.cs`, `CrmDocumentFileEndpointTests.cs`, `CrmDocumentReferenceDiagnosticsTests.cs` | list/download, echo check, PDF/ checksum/ redirect/ host-allow-list rules |
| `Collections/Crm/*`, `Collections/Rcv/CrmProjectEvidenceRealSqlTests.cs` | owner linking, eligibility, project map |
| `CustomerVerification/Integration/CrmHttpProviderEndpointsTests.cs` | API-level CRM error mapping |

Plus a **new-CRM contract suite** (to be written by the CRM team using the API-Contracts document): one test per row of Requirements R-02-T, R-06, R-07, R-10 and the error matrix (Part D). Pass criteria: 100% of required cases green; response schemas validated; p95 latency within R-13.

---

## 7. Integration and regression testing

| Area | Checks |
|---|---|
| Customer lookup | New Ticket wizard by phone: found / not found / ambiguous / CRM down ⇒ manual project+unit fallback works; ticket stores four `CrmBuyer*` ids all-or-none |
| Customer search & profile | `/Customers/Lookup`, profile page, ticket-history by `crm:{id}`; historical ticket shows live profile (no `NotFoundInCrm`) |
| Genesys | `customers/lookup`, `customers/unit-details` (with/without proof, with/without unit), `buyer-lookup`, OTP send/resend/verify (e-mail and SMS), `documents/send-copy` for all four types, idempotent retry, selection-required, foreign-record rejection |
| Documents tab | list groups, view, send; `UnitLayout` not in tab |
| Collections | owner refresh end-to-end (pages, short-page termination, rejection counts, atomic publish, failure keeps previous data), `GET api/collections/crm-owners/status`, receivables contact columns, campaign preview/export CRM notices, Genesys export blocked when feed stale |
| Failure injection | wrong secret ⇒ 401 paths; timeout ⇒ unavailable (no retry loops); HTML 200 ⇒ invalid response; redirect ⇒ refused |
| Regression | full TigerCS test suite (`src/TigerCS.Tests`), UI tests under `tools/ui-tests`, Postman collection `docs/Genesys/TigerCS-Genesys.postman_collection.json` |

---

## 8. UAT scenarios

Run in UAT with synthetic customers (Requirements R-16). Sign-off by Customer Service, Collections, Genesys/AI team and CRM team.

| ID | Scenario | Expected result |
|---|---|---|
| U-01 | Agent searches a buyer by mobile (all phone formats) | One customer, correct units, names EN/AR |
| U-02 | Agent creates ticket for a chosen unit | Ticket saved with 4 CRM ids + snapshots; reopens correctly |
| U-03 | Phone unknown | "Not found"; manual project/unit path works |
| U-04 | Phone with two customers (seeded defect) | "Ambiguous"; nothing auto-selected |
| U-05 | CRM stopped | Failed/unavailable messages; other sources (PACT/Tasleeh) unaffected; manual path works |
| U-06 | Open a **pre-cutover ticket**'s customer profile | Live profile shows (no `NotFoundInCrm`) — **identifier test** |
| U-07 | Genesys looks up caller | `crmStatus:Found`, units listed |
| U-08 | Genesys unit-details without proof | unit list, then details; financial block `VerificationRequired` |
| U-09 | OTP by e-mail, then by SMS | code received, verify ⇒ session |
| U-10 | OTP for customer without e-mail | `NO_EMAIL_ON_RECORD` |
| U-11 | send-copy Contract (single) | e-mail with PDF to the CRM e-mail, ticket Resolved |
| U-12 | send-copy with two contracts | `SelectionRequired` with labels, then success |
| U-13 | send-copy for another customer's `recordId` | 403 ownership mismatch |
| U-14 | send-copy Layout | file delivered; secret not sent to storage host |
| U-15 | CRM returns HTML/redirect for download | refused, no e-mail |
| U-16 | Same `Idempotency-Key` twice | second call returns duplicate result, one e-mail |
| U-17 | Collections owner refresh (full set) | counts reconcile; units linked; tower names; status page "Succeeded" |
| U-18 | Refresh with CRM down | failure recorded, previous data kept, exports blocked after `MaxAgeMinutes` |
| U-19 | Cancelled lead owner | not linked |
| U-20 | Project/tower mapping review | all projects map; no new `NoProjectCode` |
| U-21 | Secret rotation | calls continue after rotation window |
| U-22 | Load at agreed peak | latency targets met |

---

## 9. Checklist – deliverables required from the new CRM team before integration can begin

- [ ] Written **identifier strategy** (preserve vs. crosswalk) and, if crosswalk, the delivered mapping files and their format/version
- [ ] Confirmation that **legacy ids** (`customerId, leadId, unitId, projectId, attachmentId`) are returned verbatim
- [ ] Endpoint specification (OpenAPI or equivalent) for each of the five operations, **or** confirmation they match `TigerCS-CRM-API-Contracts.md` exactly
- [ ] Authoritative **lead-status and customer-type enum tables**; confirmation that the buyer lookup returns only sale-state leads and buyers
- [ ] Phone matching/normalisation rules and a **duplicate-phone / duplicate-customer report**
- [ ] Data-quality report: buyers with missing/invalid e-mail or mobile; units with blank number; projects without `projectCode`
- [ ] **Non-production CRM** URL + synthetic dataset with the scenarios in R-16, ids documented
- [ ] Shared secrets issued per environment, rotation procedure, owner on call
- [ ] Network: DNS, TLS certificate, IP allow-listing, firewall rules for TigerCS API and Hangfire hosts
- [ ] Document storage design: attachment ids, types 4/5/6, `Layout`/`unitplan`, file-route authentication (`X-SECRET-KEY`), `X-Content-SHA256`, max size
- [ ] Decision on `GetUnitDetails` (incl. sale block) and on `GetUnitOwners` — deployed? versions? paging stability
- [ ] Performance evidence (p95 latency, max `pageSize`, bulk export duration for the full owner set)
- [ ] Decision on the direct SQL dependency (`tblPayment`/`tblLead`) and replacement
- [ ] Decision on sales-agent/owner data (out of scope unless requested)
- [ ] Health/ping route and per-request correlation id
- [ ] Contract test suite results (R-02-T, R-06, R-07, R-10, Part D errors)
- [ ] Change calendar: freeze windows, cutover date, legacy CRM read-only retention period
- [ ] Named technical contacts for cutover and the 14-day hyper-care period

---

## 10. Cutover procedure (config-only or adapter path)

| Step | Action | Verify |
|---|---|---|
| T-14 d | Contract tests green in UAT; UAT sign-off; identifier reconciliation report accepted (100% of ids referenced by TigerCS resolve to the same entity) | sign-off record |
| T-7 d | Backup TigerCS DB; export `CollectionsCrmProjectMap`; record current `Crm__BaseUrl`, flags and Hangfire state; rehearse rollback in UAT | rehearsal log |
| T-1 d | Freeze CRM master-data migrations; final delta of CRM data; communicate maintenance window to Customer Service, Collections and Genesys owners | |
| T-0 h | Optionally disable `CrmDocuments:Enabled` and pause `collections-crm-owners-refresh` (set `CollectionsSource:CrmOwners:Enabled=false` or `BackgroundJobs:Enabled=false`); wait ≥ 30 min for OTP sessions (30 min lifetime) and in-flight sends to drain | no pending challenges |
| T+0 | Set `Crm__BaseUrl` / `Crm__SecretKey` on TigerCS API (and Hangfire host); restart/recycle app pool (options are read per request but secrets via environment require restart) | app starts; no startup guard failures |
| T+10 m | Smoke tests: buyer lookup (known test buyer), unit details, document list+download for a test lead, one Genesys test call | all green |
| T+30 m | Re-enable flags; trigger owner refresh once and inspect `GET /api/collections/crm-owners/status` (Succeeded, counts within ±1% of CRM) | status page |
| T+2 h | Business smoke: create 3 real tickets by phone; open 3 historical customer profiles | no `NotFoundInCrm` |
| T+24 h | Review logs for `CRM … returned`, `Unauthorized`, `InvalidResponse`, timeouts | thresholds below |

## 11. Rollback procedure

**Trigger conditions** (any): buyer-lookup failure rate > 5% over 15 min; any cross-customer data exposure; `NotFoundInCrm` on historical profiles; owner refresh failing 2 consecutive runs; Genesys document delivery failures > 10%.

1. Set `Crm__BaseUrl` and `Crm__SecretKey` back to the legacy values; recycle the app pool(s). This is the whole rollback in the config-only path because TigerCS stores only ids, not CRM data.
2. Pause the owner refresh job, then trigger one refresh against the legacy CRM and confirm `Succeeded` (the previous good run is preserved by design; a failed run never overwrites it).
3. Let OTP challenges/sessions expire (≤30 min); disable `CrmDocuments:Enabled` meanwhile if needed.
4. Tickets created during the window carry new-CRM ids. If ids were **preserved**, they remain valid. If ids differed, list them (`Tickets` where `CreatedAt ≥ cutover` and `CrmBuyerCustomerId IS NOT NULL`) and reconcile through the crosswalk **before** re-attempting.
5. Keep the legacy CRM running and read-only for at least **14 days** after cutover (**[Requires Confirmation]** retention) so rollback remains possible.
6. If an identifier remap in TigerCS had been executed, rollback requires restoring from the pre-cutover backup (hence the dry-run + backup requirement in §3.3).

---

## 12. Risks and blockers

| # | Risk / blocker | Likelihood | Impact | Mitigation |
|---|---|---|---|---|
| 1 | Identifier change (§3.2) | Med | Critical/High | §3.3; blocking decision |
| 2 | Id reuse for different entities | Low | Critical | reserve ranges; reconciliation sample checks |
| 3 | Contract drift (field names, nullability, status codes) | Med | High | contract suite + schema validation |
| 4 | Legacy docs conflict on what is deployed (`GetUnitOwners`, `GetUnitDetails`, documents) | High | Med | explicit CRM confirmation (Q6) |
| 5 | Lead-status mapping mismatch (4 vs 8/9) | Med | High | enum sign-off; negative tests |
| 6 | Base URL with path and no trailing slash silently misroutes | Low | High | use host root or add guard (change #8) |
| 7 | 401 from new CRM is surfaced to Web as "Unauthorized" (CrmController returns 401 for CRM key rejection) | Low | Low | monitor; known quirk |
| 8 | No retry/circuit breaker in TigerCS; synchronous 15 s lookups on call-centre screens | Med | Med | latency SLA R-13; consider resilience change later |
| 9 | Collections: hard-coded companies 4/32; Hangfire off by default; feed disabled in Production config | — | Med | confirm intended Production state before relying on feed |
| 10 | Direct SQL to CRMDB (`tblPayment`/`tblLead`) | Low–Med | Med (Collections exclusions) | decision R-18 |
| 11 | E-mail/mobile data quality ⇒ OTP/document failures | Med | High | data-quality report |
| 12 | Genesys `customers/lookup` returns full contact details without proof (existing design) | existing | Privacy | out of migration scope; flag to security **[Requires Confirmation]** |
| 13 | Legacy secret may have been exposed in git history (per TigerCS config docs) | **[Requires Confirmation]** | High | new secret |
| 14 | Hidden consumers (mobile app, other systems) outside repo | **[Requires Confirmation]** | Med | stakeholder survey |
| 15 | Genesys journeys in flight at cutover | Med | Low | maintenance window and drain |

---

## 13. Post-go-live verification

| When | Check | How |
|---|---|---|
| T+1 h, +24 h, +7 d | Error rates of each CRM route | application logs (`CRM GetBuyerByPhone/GetUnitDetails/GetUnitOwners/GetCustomerDocuments…` warnings), 401/timeouts ≈ 0 |
| daily ×7 | Owner feed health | `GET /api/collections/crm-owners/status`; `database/collections-receivables/tools/verify_crm_owner_ingestion.sql` |
| daily ×7 | Document deliveries | `CrmDocumentDeliveryRequests` status distribution (Sent vs Failed; failure codes) |
| T+24 h | Data parity | 50 random pre-cutover tickets: profile loads; 50 random buyers: units equal legacy |
| T+7 d | Duplicate customers | directory: no pairs with same name+phone and different `crm:{id}` |
| T+7 d | Project map | `review_crm_project_map.sql` shows no new Unresolved |
| T+14 d | Decommission decision | legacy CRM read-only retirement; remove rollback config |
