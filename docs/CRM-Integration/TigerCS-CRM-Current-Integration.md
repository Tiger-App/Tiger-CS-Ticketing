# TigerCS – Current CRM Integration (As-Is)

| | |
|---|---|
| **Purpose** | Technical record of every dependency TigerCS has on the existing Tiger CRM, so the new in-house CRM can be built compatibly. |
| **Reviewed branch** | `main` (remote `origin/main`) |
| **Reviewed commit SHA** | `2949f97e6ce1176b66bdfb326e8a9ff39df94ed7` (2026-12-09, "Interleave Receivables Excel export rows by mobile number (#326)") |
| **Method** | Static review of source code, SQL scripts and configuration. Nothing was executed against CRM, no code or data was changed. |
| **Source of truth** | Source code. Where a document disagrees with code the code wins and the mismatch is listed in §12. |
| **Conventions** | **[Requires Confirmation]** marks anything not provable from this repository. File references are `path:line` relative to the repository root. |
| **Privacy** | No credentials, tokens or real customer data appear here. All JSON samples are synthetic. |

Companion documents: `TigerCS-CRM-API-Contracts.md` (wire contracts), `New-CRM-Integration-Requirements.md` (requirements matrix for the new CRM team), `TigerCS-CRM-Migration-and-UAT-Plan.md` (plan and checklists).

---

## 1. Summary

* TigerCS talks to the legacy CRM (an ASP.NET MVC 4.7 application, `src/TigerCS.Integrations/Modules/CrmIntegration/CrmGatewayOptions.cs:35-41`) through **five HTTP routes under `{Crm:BaseUrl}/TicketingSystem/`**, all authenticated by a shared secret in the `X-SECRET-KEY` header, plus **one direct SQL read** of the CRM database.
* **Implemented and invoked against CRM today:** `GetBuyerByPhone`, `GetUnitDetails`, `GetUnitOwners`, `GetCustomerDocuments`, `GetCustomerDocumentFile` (and, for unit layouts only, a GET of a stored `fileUrl`).
* **Not implemented against CRM (fail closed):** unit-by-id, unit search, unit contacts, customer search by phone. With `Crm:Provider=Http` they resolve to `UnimplementedCrmHttpGateway` (`src/TigerCS.Integrations/Modules/CrmIntegration/UnimplementedCrmHttpGateway.cs:32-69`) and always throw "CRM unavailable".
* **Verification status of the CRM side (from code comments only):**

| CRM route | CRM-side status claimed in the repository | Evidence |
|---|---|---|
| `GetBuyerByPhone` | Implemented and manually verified | `CrmBuyerHttpGateway.cs:11-13`, `CrmGatewayOptions.cs:15-22` |
| `GetUnitDetails` | **Proposed contract, not verified against a deployed CRM**; 404 is tolerated | `CrmUnitDetailsHttpContracts.cs:3-11`, `CrmUnitDetailsHttpGateway.cs:18-25` |
| `GetUnitOwners` | **Contradictory**: docs say "implemented in CRM and tested (total=10086)", code comments say "CRM does not publish this endpoint yet" | `docs/Collections/CRM-GetUnitOwners-Contract.md:3` vs `CrmUnitOwnersHttpGateway.cs:12` **[Requires Confirmation]** |
| `GetCustomerDocuments` / `GetCustomerDocumentFile` | Wired, feature flag `CrmDocuments:Enabled=false` by default; CRM-side insertion code exists in `docs/Genesys/crm-insertion/` | `CrmDocumentHttpGateway.cs`, `appsettings.json:326-334` **[Requires Confirmation]** that CRM deployed them |

* **No mobile app** and no other client in the repository calls CRM. The only CRM callers are `TigerCS.Api` (server) and, through the API, `TigerCS.Web`.

---

## 2. System landscape and boundaries

```mermaid
flowchart TB
  subgraph Callers["Callers of TigerCS"]
    AG["CS agents (browser)"]
    GW["Genesys Cloud AI / bots"]
    QS["Queueing system"]
  end
  TGW["TigerGroupWeb (proxy, OAuth client credentials)"]
  subgraph TigerCS["TigerCS (system boundary)"]
    WEB["TigerCS.Web (Razor)"]
    API["TigerCS.Api (ASP.NET Core, JWT)"]
    APP["Application services"]
    GWY["CRM gateways (TigerCS.Integrations)"]
    DB[("TigerCS SQL Server")]
    BG["Hangfire jobs (off by default)"]
  end
  subgraph CRM["Existing Tiger CRM (data owner of customers, leads, units, documents)"]
    TS["/TicketingSystem/* (MVC 4.7)"]
    CRMDB[("CRMDB SQL")]
    ST[("Private document storage (S3)")]
  end
  PACT["PACT / EDSM (finance) - out of scope except CRM-PACT linking"]
  AG --> WEB --> API
  GW --> TGW --> API
  QS --> API
  API --> APP --> GWY
  APP --> DB
  BG --> APP
  GWY -- "HTTPS + X-SECRET-KEY" --> TS
  TS --> CRMDB
  TS --> ST
  APP -. "direct SQL (read-only, optional)" .-> CRMDB
  APP -- "separate integration" --> PACT
```

**Data ownership.** CRM owns customers, leads, units, projects, sales and documents. TigerCS owns tickets, interactions, verification sessions, OTP challenges, delivery requests and Collections state. TigerCS stores **CRM identifiers and a few display snapshots**, never a replica of CRM master data, except the Collections owner feed (§7.3) which is a deliberate local copy.

**Out of scope here** (separate integrations, mentioned only where they touch CRM): PACT/EDSM finance (`PactApi`), Tasleeh, Genesys Cloud outbound, SMS, SMTP e-mail, Identity (TigerCS issues its own JWT; no external identity service).

---

## 3. Configuration and authentication

### 3.1 CRM configuration keys (`CrmGatewayOptions`, section `Crm`)

| Key | Env var | Default | Notes |
|---|---|---|---|
| `Crm:Provider` | `Crm__Provider` | `"Http"` (`CrmGatewayOptions.cs:33`) | `Http` or `Mock`. `Mock` is refused outside Development/Testing at startup (`CrmGatewaySafety.cs:46-48`, `Program.cs:174-186`). Governs only `ICrmGateway`, `ICrmCustomerLookupGateway`, `ICrmUnitDetailsGateway`, `ICrmDocumentGateway`. **`GetBuyerByPhone` and `GetUnitOwners` have no Mock and ignore this switch.** |
| `Crm:BaseUrl` | `Crm__BaseUrl` | none in code; committed `https://tigercrm.tigergroup.ae:8014` in `appsettings.json:13` and `appsettings.Development.json`; Production/UAT inherit it | Read lazily per request; a blank value does not stop startup, calls return "unavailable" |
| `Crm:SecretKey` | `Crm__SecretKey` | none; **never committed** | Sent as `X-SECRET-KEY`; CRM reads it as `AppSettings["TicketingSecretKey"]` (`CrmGatewayOptions.cs:44-52`) |
| `Crm:DocumentFileHosts` | `Crm__DocumentFileHosts__0` | `["s3.amazonaws.com"]` (`appsettings.json:14-16`) | Extra https hosts a unit-layout `fileUrl` may be fetched from, **anonymously** |
| `Crm:MaxDocumentBytes` | `Crm__MaxDocumentBytes` | 10 485 760 | Not set in any appsettings; code default applies |
| `ConnectionStrings:CrmDatabase` | `ConnectionStrings__CrmDatabase` | committed value has an empty password (`appsettings.json:31`) | Used only by the optional Collections down-payment read (§7.4) |
| `CollectionsSource:CrmOwners:*` | `CollectionsSource__CrmOwners__*` | see §7.3 | Bulk owner feed settings |
| `CrmDocuments:*` | `CrmDocuments__*` | `Enabled=false` | Gates OTP and document-copy flows (§8) |
| `Genesys:Enabled` | `Genesys__Enabled` | **[Requires Confirmation]** per environment | Gates Genesys customer lookup/unit-details |

Environment overrides: only `appsettings.json` and `appsettings.Development.json` contain a `Crm` section. UAT and Production inherit `Provider=Http` and the committed `BaseUrl`; Production deployment guidance asks operators to confirm `Crm__BaseUrl` (`docs/Production-Deployment.md:116`). `BackgroundJobs:Enabled=false` in base, Development and Production (`appsettings.json:234-236`).

### 3.2 How TigerCS authenticates to CRM

* Header `X-SECRET-KEY: <shared secret>` on every call, server-to-server, no user identity, no OAuth, no per-call signing. Implemented in `CrmBuyerHttpGateway.cs:67`, `CrmUnitDetailsHttpGateway.cs:54`, `CrmUnitOwnersHttpGateway.cs:25`, `CrmDocumentHttpGateway.cs:78,123`.
* The secret is never logged (only masked phone numbers, exception types).
* Document gateway: redirects are **not followed** (`IntegrationsServiceCollectionExtensions.cs:131`), the secret is sent only to the CRM origin, HTML 200 bodies are rejected.
* A missing secret does not stop startup; each gateway returns a "NotConfigured/Unavailable" outcome.

### 3.3 How callers authenticate to TigerCS (for completeness)

JWT bearer, HS256, issuer `TigerCS.Api`, audience `TigerCS.Web` (`Program.cs:86-87,140-165`). Genesys never calls TigerCS directly: TigerGroupWeb authenticates Genesys with OAuth client credentials and forwards as a configured *service identity* (an employee account), which `ServiceIdentityRestriction.cs:44-82` limits to endpoints behind policy `CustomerVerification` (roles CsAgent/CsSupervisor, plus System Administrator override). A second scheme `QueueingApiKey` serves only the queueing endpoint.

### 3.4 HTTP client behaviour

| Client | Timeout | Retry | Redirects | Source |
|---|---|---|---|---|
| Buyer lookup | 15 s | none | default | `IntegrationsServiceCollectionExtensions.cs:196-205` |
| Unit details | 15 s | none | default | `:95-104` |
| Documents (list + file) | 30 s | none | **disabled** | `:120-131` |
| Unit owners (per page) | 120 s | none | default | `:184-192` |

There is **no Polly/resilience handler, no retry, no circuit breaker** anywhere in the CRM path (searched `src/TigerCS.Integrations`). The next user action or the next cron tick is the retry. Document sends can be retried by the caller with the same `Idempotency-Key`.

**Latent risk (verified in code):** every CRM gateway sets `client.BaseAddress = new Uri(options.BaseUrl)` and calls relative paths such as `TicketingSystem/GetBuyerByPhone`. If the new CRM's base URL contains a path segment (e.g. `https://crm.example/api`) **without a trailing slash**, .NET relative resolution drops the last segment and every call silently goes to the wrong path. (The PACT client has a `ResolveBaseAddress` guard; the CRM clients do not.) The new CRM should either serve `/TicketingSystem/*` at the host root or the base URL must end with `/`.

---

## 4. CRM API inventory (TigerCS → CRM)

Total **5 HTTP operations** invoked + **1 reference fetch** + **1 direct database read**. Full wire contracts are in `TigerCS-CRM-API-Contracts.md`.

| # | CRM operation | Method + path | TigerCS gateway (file:line) | CRM-side status | Consuming features |
|---|---|---|---|---|---|
| C1 | **GetBuyerByPhone** | `GET /TicketingSystem/GetBuyerByPhone?phoneNumber=` | `CrmBuyerHttpGateway.GetBuyerByPhoneAsync` `:50` (URL `:65`) | Verified (claimed) | New Ticket wizard, customer search, Genesys lookup, OTP, document copy, unit details, customer profile, collections link/transfer |
| C2 | **GetUnitDetails** | `GET /TicketingSystem/GetUnitDetails?customerId=&unitId=[&leadId=][&includeSale=true]` | `CrmUnitDetailsHttpGateway.GetUnitDetailsAsync` `:38` (URL `:48-53`) | Proposed / unverified | `POST /api/genesys/customers/unit-details` |
| C3 | **GetUnitOwners** | `GET /TicketingSystem/GetUnitOwners?page=&pageSize=` | `CrmUnitOwnersHttpGateway.GetPageAsync` `:19` (URL `:24`) | Contradictory docs/code **[Requires Confirmation]** | Collections owner refresh job |
| C4 | **GetCustomerDocuments** | `POST /TicketingSystem/GetCustomerDocuments` | `CrmDocumentHttpGateway.ListAsync` `:69` (path const `:62`) | Wired; flag off **[Requires Confirmation]** | Genesys document copy, agent-desk Documents tab |
| C5 | **GetCustomerDocumentFile** | `POST /TicketingSystem/GetCustomerDocumentFile` | `CrmDocumentHttpGateway.DownloadAsync` `:104` (path const `:96`) | Insertion code provided **[Requires Confirmation]** | same as C4 |
| C5b | Unit-layout file | `GET {fileUrl}` (CRM origin or allow-listed host) | `DownloadByFileUrlAsync` `:144`, `ResolveFileReference` `:314` | n/a (storage reference) | Genesys document copy (UnitLayout only) |
| C6 | Direct SQL to CRMDB | `SELECT … tblPayment JOIN tblLead` | `src/TigerCS.Infrastructure/Modules/Collections/PactSqlReceivablesSource.cs:178-217` | Schema dependency | Collections down-payment exclusion; only when `ApplyLegacyExclusions=true` (default false) |

**Operations the code expects but CRM does not provide (fail closed, `UnimplementedCrmHttpGateway`):**

| Port | Proposed route (`docs/Genesys/CRM-Required-Contracts.md` §4, proposal only) | Effect today |
|---|---|---|
| `ICrmGateway.GetUnitAsync` | `GET /TicketingSystem/GetUnit?crmUnitId=` | `GET /api/crm/units/{id}` → 502 `crm-unavailable` always |
| `ICrmGateway.SearchUnitsAsync` | `GET /TicketingSystem/SearchUnits?unitNumber=&propertyName=` | `GET /api/crm/units/search` → 502 |
| `ICrmGateway.GetContactsAsync` | `GET /TicketingSystem/GetUnitContacts?crmUnitId=` | `GET /api/crm/units/{id}/contacts` → 502 |
| `ICrmCustomerLookupGateway.SearchByPhoneAsync` | none documented | CRM leg of the intake-record customer lookup is always `Failed` |

These do **not** need to be built for current production behaviour (the buyers-only Phase-1 decision, `CRM-Required-Contracts.md:112-117`), but they are the documented extension path for tenants, representatives and unit-number search.

---

## 5. TigerCS APIs that depend on CRM (exposed by TigerCS)

These are **exposed by TigerCS** to other systems/screens. Their contracts must not change when CRM is replaced. Request/response shapes are in the API-Contracts document.

| Exposed endpoint | Consumer | Auth / policy | CRM calls triggered | Source |
|---|---|---|---|---|
| `GET /api/genesys/customers/lookup?phoneNumber=` | Genesys (via TigerGroupWeb) | `CustomerVerification` | C1 | `GenesysController.cs:449` |
| `POST /api/genesys/customers/unit-details` | Genesys | `CustomerVerification` | C1 + C2 | `GenesysController.cs:508` |
| `POST /api/genesys/tickets` | Genesys | `CustomerVerification` | C1 (enrichment only; never blocks) | `GenesysController.cs:116` |
| `POST /api/genesys/verification/buyer-lookup` | Genesys | `CustomerVerification`; `CrmDocuments:Enabled` | C1 | `GenesysVerificationController.cs:145` |
| `POST /api/genesys/verification/otp/send` | Genesys | same | C1 | `:175-194` |
| `POST /api/genesys/verification/otp/resend` | Genesys | same | C1 | `:205` |
| `POST /api/genesys/verification/otp/verify` | Genesys | same | none (consumes challenge) | `:232` |
| `POST /api/genesys/documents/send-copy` | Genesys | same + `Idempotency-Key` | C1, C4, C5/C5b | `GenesysDocumentsController.cs:71-96` |
| `GET /api/customers/{customerKey}/documents` | Web (agent) | `AuthenticatedStaff` + `Customers.View` | C1, C4 | `CustomerDocumentsController.cs:35-52` |
| `GET /api/customers/{key}/documents/{crmLeadId}/{type}/{recordId}/file` | Web | same | C1, C4, C5 | `:64-93` |
| `POST /api/customers/{key}/documents/send` | Web | `Customers.Send` + `Idempotency-Key` | C1, C4, C5 | `:104-126` |
| `GET /api/crm/buyers?phoneNumber=` | Web New Ticket | `CustomerVerification` + `Tickets.Create` | C1 | `CrmController.cs:151-192` |
| `GET /api/crm/units/{id}`, `/units/search`, `/units/{id}/contacts` | none live (always 502 under Http) | same | none (fail closed) | `CrmController.cs:49,78,108` |
| `GET /api/customers/search?phoneNumber=` | Web | `Customers.View` | C1 | `CustomerHistoryController.cs:49-63` |
| `GET /api/tickets/{ticketId}/customer-profile` | Web | `Tickets.View` | C1 | `TicketsController.cs:~208` |
| `GET /api/tickets/{id}/collections-transfer-options` | Web | ticket permission | C1 | `TicketsController.cs:~260` |
| `GET /api/collections/customers/lookup?phone=` and `/customers/crm/{id}/units` | Web (Collections) | `AuthenticatedStaff` + `CanReadFinancials` | C1 | `CollectionsUnitsController.cs:90,110` |
| `GET /api/collections/crm-owners/status` | Web (Collections) | same | none (reads local copy) | `:139` |
| Collections Receivables / Campaigns / Review endpoints | Web | `AuthenticatedStaff` | none live (read local owner copy from C3) | `PactReceivablesController`, `CollectionsCampaignsController`, `CollectionsReviewController` |
| `POST /api/verification-sessions` | Web/Genesys | `CustomerVerification` + `Tickets.Create` | none (uses cached `UnitReferences`/`ContactReferences`) | `VerificationSessionsController.cs:213` |

---

## 6. Functional integration areas (verified)

| Requested area | Exists? | Where / how |
|---|---|---|
| Customer lookup by **mobile number** | **Yes** | C1 `GetBuyerByPhone`. Phone is the only lookup key. |
| Customer lookup by **customer ID** | **Indirect only** | There is no CRM-by-id call. A CRM customer id is resolved by re-running C1 with one of the customer's known phones and requiring `CustomerId == requested` (`CustomerProfileAppService.cs:139-147`, `GenesysVerifiedBuyerResolver.cs:44-95`, `CustomerDocumentsAppService.ResolveCustomerAsync` tries up to 5 phones). |
| Customer profile / contact info | **Yes (C1)** | name EN/AR, mobile, email come from `customer{}`; edits are TigerCS-local (`CustomerProfileOverrides`) and never written back to CRM. |
| Buyers and customer types | **Yes** | Only `customerType == 1` (Buyer) is accepted, hard-coded (`CrmBuyerLookupAppService.cs:60,119-120`; `BuyerCustomerType=1` for owners feed). Tenants/representatives are explicitly unsupported. |
| Leads and lead statuses | **Yes** | `leadId`, `leadStatus`, `leadStatusName` from C1/C3. See status conflict in §12. |
| Projects and units | **Yes** | `projectId`, `projectName`, `projectArabicName`, `projectCode`, `unitId`, `unitNumber`, `unitStatus`, `unitType`, `floorNumber` (C1); tower/bedrooms/area/parking/handover/completion (C2). |
| Unit ownership / customer-unit relationship | **Yes** | Implicit in C1 (`buyers[].units[]`), bulk in C3 (one row per lead×customer). |
| Sales agents / CRM customer owners | **No such CRM integration exists** | Searched code: no sales-agent or "customer owner" field is read from CRM. "OwnerId" in the brief has **no counterpart**; "owner" in TigerCS means the unit owner (buyer) in the Collections feed. **[Requires Confirmation]** whether the new CRM is expected to supply sales agents. |
| Customer contracts and documents | **Yes** | C4/C5/C5b. Types Contract(`TigerContract`), ReservationForm, RegistrationReceipt, UnitLayout(`Layout`). |
| Document retrieval, verification, delivery | **Yes** | OTP identity proof (TigerCS-side), CRM ownership re-check, download, e-mail delivery as PDF attachment (§8). |
| Collections & CRM owner synchronisation | **Yes** | C3 hourly job → local tables (§7.3). |
| Genesys AI customer identification & document requests | **Yes** | §9. |
| Webhooks / push from CRM to TigerCS | **None** | Searched: no inbound CRM callbacks. All integration is pull. |
| CRM write-back from TigerCS | **None** | Controllers/remarks state nothing is written to CRM (`CustomersController.cs:14,83,138,174`). Integration is strictly read-only. |

**Additional CRM dependencies discovered:** (a) direct SQL on CRMDB (`tblPayment`, `tblLead`), (b) CRM project → PACT tower mapping tables, (c) CRM-supplied `projectCode` used to derive PACT unit codes (`TP140-101`), (d) `TicketCollectionsUnits.UnitRef = crm:{unitId}`, (e) a legacy cache (`UnitReferences`/`ContactReferences`) populated by the unimplemented `ICrmGateway`, (f) IIS readiness script reads the CRM site state (`tools/deploy/Test-IisReadiness.ps1:38-39`, read-only, deployment-only).

---

## 7. Detailed flows

### 7.1 Customer lookup by mobile number

```mermaid
sequenceDiagram
  participant U as Agent (Web) / Genesys
  participant API as TigerCS.Api
  participant S as CrmBuyerLookupAppService
  participant G as CrmBuyerHttpGateway
  participant CRM as CRM /TicketingSystem/GetBuyerByPhone
  U->>API: phone number
  API->>S: GetBuyerByPhoneAsync(phone)
  S->>G: GetBuyerByPhoneAsync
  G->>CRM: GET ?phoneNumber=... + X-SECRET-KEY (15 s)
  CRM-->>G: 200 {success, found, buyers[]} / 401 / 404 / 400 / 5xx
  G-->>S: Success | NotFound | Unauthorized | InvalidResponse | Unavailable
  Note over S: keep units with customerType=1 and unitId>0,<br/>drop empty customers, merge same customerId,<br/>2+ distinct customerIds give AmbiguousCustomerMatch
  S-->>API: result (never auto-selects a unit)
  API-->>U: mapped status (Found / NotFound / AmbiguousMatch / Failed)
```

Rules (`CrmBuyerLookupAppService.cs:62-120`): no lead-status re-filter (CRM decides Sold/Contract); a phone must resolve to **exactly one** CRM customer or the result is *ambiguous* and nothing is chosen; a unit is never auto-selected except in `otp/send` when exactly one eligible unit exists. No caching — CRM is called live each time.

Failure semantics differ by caller (important for the new CRM's error contract): `GET /api/genesys/customers/lookup` always returns 200 with `crmStatus:"Failed"`; `unit-details` returns 502 `CRM_UNAVAILABLE`; OTP routes 502/503; `send-copy` maps buyer-lookup outage to retryable 503 `DOCUMENT_SOURCE_UNAVAILABLE`; `GET /api/crm/buyers` maps CRM 401 to HTTP **401** (`CrmController.cs:151-192`).

### 7.2 Customer and unit retrieval (agent New Ticket / profile / Genesys unit details)

```mermaid
flowchart TD
  A[Phone number] --> B[GetBuyerByPhone C1]
  B -->|Found, exactly one customer| C[Units list: leadId, unitId, unitNumber, project*, leadStatus*]
  B -->|NotFound / Ambiguous / Failed| M[Manual project + unit path, nothing linked]
  C --> D{Unit chosen by agent / customer}
  D --> E[Ticket stores CrmBuyer* ids + 3 name snapshots - NO server-side CRM re-validation]
  D --> F{Genesys unit-details?}
  F -->|no unitId| G[Return eligible units, UnitSelectionRequired]
  F -->|unitId + OTP-verified session| H[C2 GetUnitDetails includeSale=true]
  F -->|unitId, no proof| I[C2 GetUnitDetails includeSale=false]
  H --> J[Enrichment + sale price/registration cost if sale.leadId == bound leadId]
  I --> J
```

Ticket creation never calls CRM; it only checks that the four ids are all-set or all-null and `CrmBuyerUnitId > 0` (`TicketCreationAppService.cs:131-153`). The comment at `NewTicket.cshtml.cs:163` ("re-validates server-side") is wrong (§12).

### 7.3 Collections: CRM owner synchronisation (background)

```mermaid
flowchart TD
  H["Hangfire recurring job collections-crm-owners-refresh<br/>cron 15 * * * * (hourly), RefreshOnStartup"] --> R[CollectionsCrmOwnersRefreshService.RefreshAsync]
  R --> P["Loop pages: GET GetUnitOwners?page=n&pageSize=1000<br/>(120 s/page, max 500 pages)"]
  P -->|short page| E[Evaluate each row]
  P -->|any page fails| F["Abort run, record failure, keep previous data"]
  E --> S["Store to CollectionsCrmUnitOwner under new RunId (JSON, 1000/chunk)"]
  S --> PU["usp_Collections_PublishCrmUnitOwners:<br/>resolve project code/company/tower, flip CurrentRunId atomically, delete old runs"]
  PU --> ST[("CollectionsCrmOwnerState (status endpoint)")]
  ST --> USE["Receivables / Campaigns / Review / Genesys dispatch read local copy only"]
```

Job and flags: `BackgroundJobs:Enabled` must be true **and** `CollectionsSource:CrmOwners:Enabled` true (base config true; Production false), else the job is not registered (`BackgroundJobServiceCollectionExtensions.cs:340-350`). **Hangfire is off by default in every committed environment**, so the feed only loads where operators enable it. Only `CollectionsCrmOwnersRefreshJob` calls the refresh service; there is no HTTP trigger. No lock, no retry (`[AutomaticRetry(Attempts=0)]`).

Row eligibility (`CollectionsCrmOwnersRefreshService.cs:117-131`, in order): `customerType == 1` else `NotBuyer`; `CrmSaleEligibility` (name decides: not containing "cancel" and equal to Sold/Contract; numeric fallback `[8,9]` only when no name is sent) else `NotSoldOrContractOrCancelled`; project code present (fallback: verified project map, only when exactly one code) else `NoProjectCode`; unit number present; `projectCode-unitNumber` must be listable (no `*`, not `0`). If no eligible row remains the run fails and previous data is kept. Page size clamped 10–5000; the loop ends on a page shorter than `pageSize` (**`total` is ignored**).

Freshness: `MaxAgeMinutes` default 360. Not loaded / stale / unreadable store **blocks Genesys exports** and tags units `CrmUnavailable`; the CRM data is never silently treated as "no value" (`CollectionsUnitLinkService.cs:75-83`).

Contact precedence: CRM mobile/e-mail first; PACT fills gaps; differing normalised phones ⇒ `ContactSourceConflict`; several CRM customers ⇒ `CrmCustomerAmbiguous`. For campaign dialling the **mobile comes from CRM only**, and only when exactly one distinct CRM customer is linked (`CollectionsContactLinker.cs:65-70`).

Company resolution (`database/collections-receivables/V012…sql`): verified project map → `CollectionsTowers` → exact unit code in exactly one PACT company snapshot → else `Ambiguous`. Companies **4 (Dubai) and 32 (Sharjah) are hard-coded** (`BackgroundJobServiceCollectionExtensions.cs:321`, `V012:176`).

On-demand path (separate from the bulk feed): `CustomerUnitLinkService` calls C1 per phone and writes `CollectionsCrmProjectMapEvidence` rows when a CRM unit number matches the same customer's PACT contract apartment (`CustomerUnitLinkService.cs:189-227`).

### 7.4 Direct CRMDB read (Collections)

`PactSqlReceivablesSource.ReadDownPaymentsAsync` (`:178-217`) reads `tblPayment` joined to `tblLead` where payment `Type IN (2,3)` (booking, down payment) and `Status != 6`, via connection string name `CollectionsSource:PactReceivables:CrmConnectionStringName` (default `CrmDatabase`). Active only when `ApplyLegacyExclusions` is true (false in committed config). If the new CRM replaces CRMDB this query breaks → **[Requires Confirmation]** whether the feature is used in Production.

---

## 8. Customer document delivery flow

```mermaid
sequenceDiagram
  participant GN as Genesys AI
  participant API as TigerCS (/api/genesys/*)
  participant CRM as CRM
  participant MAIL as SMTP
  GN->>API: verification/buyer-lookup (phone)
  API->>CRM: GetBuyerByPhone
  API-->>GN: masked contact, eligible units
  GN->>API: otp/send (phone, crmUnitId?)
  API->>CRM: GetBuyerByPhone (resolve e-mail/mobile on record)
  API-->>GN: challengeId (code sent by TigerCS to CRM-held e-mail/SMS)
  GN->>API: otp/verify (challengeId, code)
  API-->>GN: verificationSession (binds customerId + leadId, 30 min)
  GN->>API: documents/send-copy (sessionId, documentType, recordId?) + Idempotency-Key
  API->>CRM: GetBuyerByPhone (live re-confirm customer + lead)
  API->>CRM: POST GetCustomerDocuments {CustomerID, LeadID, DocumentType}
  API-->>GN: 200 SelectionRequired (choices) if several
  API->>CRM: POST GetCustomerDocumentFile {…AttachmentId}  (UnitLayout: GET fileUrl)
  API->>MAIL: e-mail PDF to the e-mail CRM holds (never caller-supplied)
  API-->>GN: Sent / Queued / DeliveryUnconfirmed
```

Key rules (`CrmDocumentCopyAppService.cs:96-262`): the session must be OTP-verified and bound to one customer+lead; recipient is **only** the e-mail on the CRM record; document list must echo the same `customerId`/`leadId` or is refused; a requested `recordId` must be in the list just returned; downloads must be complete PDFs (`%PDF-` … `%%EOF`, ≤10 MB, `X-Content-SHA256` checked when sent); 15-minute duplicate suppression; idempotency on `(caller, Idempotency-Key)`. A ticket is auto-closed (Resolved on Sent, Cancelled on failure). The feature is behind `CrmDocuments:Enabled` (default **false**, Production guard `AllowInProduction`). Document delivery is **e-mail only**; SMS is used only for OTP. WhatsApp returns 501.

Agent-desk variant: `CustomerDocumentsAppService` (Documents tab lists ReservationForm, Contract, RegistrationReceipt — **UnitLayout is not in the tab**), same CRM calls, sends via `Customers.Send` permission.

---

## 9. Genesys AI → TigerCS → CRM

```mermaid
flowchart LR
  GC[Genesys Cloud / AI bot] -->|OAuth client credentials| TGW[TigerGroupWeb proxy]
  TGW -->|JWT of integration service account| API[TigerCS API /api/genesys/*]
  API --> L[customers/lookup]
  API --> UD[customers/unit-details]
  API --> VB[verification/buyer-lookup, otp/*]
  API --> DC[documents/send-copy]
  API --> TK[tickets POST/PATCH]
  L -->|C1| CRM[(Existing CRM)]
  UD -->|C1 + C2| CRM
  VB -->|C1| CRM
  DC -->|C1 + C4 + C5| CRM
  TK -.->|C1 enrichment only| CRM
  subgraph TigerCS-owned
    OTP[(OTP challenges, sessions, delivery requests)]
  end
  VB --- OTP
  DC --- OTP
```

Genesys-visible identifiers: customer reference `crm:{customerId}`, `unitId`, `leadId`, `crmUnitId` (string of `unitId`), `recordId` (CRM `attachmentId` as string, or `LAYOUT-{leadId}`). Because Genesys stores and replays these, **changing identifiers breaks in-flight bot journeys** (§ID impact in the Migration plan).

Behaviours worth knowing:
* `GET /api/genesys/customers/lookup` returns the **full** CRM name, e-mail, mobile and units to Genesys without proof of identity (unlike OTP lookup, which masks) — a data-exposure design point the new CRM team should be aware of (`GenesysController.cs:449-475`).
* `POST /api/genesys/tickets` does not snapshot CRM ids on the ticket; the lookup outcome is only an audit string (`GenesysInquiryIngestionAppService.cs:722-790`).
* Screen-pop and agent-context make no CRM calls.

---

## 10. Where CRM identifiers are stored in TigerCS (all tables)

| Table | CRM column(s) | Type / null | Written by | Read by |
|---|---|---|---|---|
| `Tickets` | `CrmBuyerCustomerId`, `CrmBuyerLeadId`, `CrmBuyerUnitId`, `CrmBuyerProjectId` | int NULL (all-or-none) | `Ticket.CreateVerifiedFromCrmBuyer` (`Ticket.cs:498-505`) from client-supplied request | profile, history, collections transfer, tower resolver |
| `Tickets` | `CrmBuyerCustomerName` (200), `CrmBuyerProjectName` (200), `CrmBuyerUnitNumber` (50) | nvarchar NULL | same | ticket details, project catalog (`ProjectCatalogRepository.cs:15-56`) |
| `Tickets` | `VerificationStatus` (Unverified/PendingCrmVerification/Verified) | tinyint NOT NULL | ticket factories | reports |
| `Tickets` | `UnitReferenceId`, `ContactReferenceId` | int NULL FK | legacy cache path | legacy |
| `IntakeRecords` | `CrmVerificationStatus` | tinyint NOT NULL | intake | workflow |
| `UnitReferences` | `CrmUnitId` (64, **unique**), `UnitNumber` (50), `PropertyName`, `TowerName`, `UnitType`, `LastSyncedAtUtc` | | `CrmBuyerVerificationCache`, `CrmUnitLookupAppService` | verification sessions |
| `ContactReferences` | `CrmContactId` (64, **unique**; format `{customerId}-{unitId}` for buyers), `DisplayName`, `ContactChannel`, `ContactType` | | same | same |
| `VerificationSessions` | `CrmBuyerCustomerId`, `CrmBuyerLeadId` int NULL, `ProofChallengeId`, snapshot columns | | OTP verify | document copy, unit-details proof |
| `CustomerOtpChallenges` | `CrmCustomerId`, `CrmLeadId` int NOT NULL; indexes on (CrmCustomerId, CreatedAtUtc) and (CallerEmployeeId, CrmCustomerId, CrmLeadId, Status) | | OTP send | verify/resend |
| `CrmDocumentDeliveryRequests` | `CrmCustomerId`, `CrmLeadId` int NULL, `CrmRecordId` nvarchar(100) NOT NULL (the CRM `attachmentId`/`LAYOUT-n`), `DocumentType` tinyint; unique `(CallerEmployeeId, IdempotencyKey)` | | send-copy | duplicate suppression, audit |
| `CustomerProfileOverrides` | `CrmBuyerCustomerId` int NULL, `CustomerKey` (`crm:{id}`, varchar 300, unique), `IdentityKind` (1=CRM) | | profile edits | profile pages |
| `CustomerPropertyAssociations` | `CustomerKey`, manual `ProjectName`/`UnitNumber` (no CRM id, manual only) | | agents | profile |
| `TicketCollectionsUnits` | `UnitRef` (`crm:{unitId}` or `pact:{unitId}`), TowerId/Code/Name, CompanyId | | collections transfer | routing |
| `CollectionsReminders` | `CrmCustomerId` bigint NOT NULL | | reminders (financial-source account id) | reminders |
| `CollectionsCrmUnitOwner` (SQL V010/V012) | `LeadId`, `LeadStatus`, `CrmCustomerId`, `CrmUnitId`, `ProjectId` (int NOT NULL), `ProjectCode`, `UnitNumber`, `UnitKey` (e.g. `TP140-101`), name/mobile/e-mail raw+normalised, `ProjectName`, `TowerNumber`, `CompanyId`, `CompanySource` | | owner refresh | Collections |
| `CollectionsCrmOwnerState` | run pointer, counts, `LastError`, `LastNote` | single row | refresh | status endpoint |
| `CollectionsCrmProjectMap` | `CrmProjectId`, `ProjectCode`, `CompanyId`, `CrmProjectName`, `VerifiedBy`, `IsActive` | | operators / review script | publish proc, ticket tower resolver |
| `CollectionsCrmProjectMapEvidence` | `CrmProjectId`, `ProjectCode`, `CompanyId`, `CrmUnitId`, `CrmCustomerId`, `UnitNumber`, `PactTenantId`, `PactUnitCode` | | `CustomerUnitLinkService` | review script |

Not stored anywhere in TigerCS: CRM customer type, lead status name (except the owner table's numeric status), unit status/type, sales agent/owner, document file contents or `fileUrl`, CRM e-mail/phone for tickets (phone lives on intake/interaction rows). Audit entries (`AuditEntry`) contain no CRM identifiers except OTP audit actions (`CustomerOtpSent/Verified/WrongCode/Locked`) which carry CRM ids and masked destinations (`CustomerOtpAppService.cs`). There is **no foreign key to any CRM table**; all CRM ids are plain integers/strings.

`CustomerProfileChange.CrmSync` source exists as an enum value but no writer uses it (`CustomerProfileChange.cs:12`).

---

## 11. Web application and mobile dependencies

* `TigerCS.Web` never talks to CRM; it calls TigerCS API with a server-held bearer token. The Web config has no `Crm` keys.
* Screens and the TigerCS API each depends on: **New Ticket** (`api/crm/buyers`, `api/intake-records/{id}/customer-lookup`, `api/projects`, `POST api/tickets`), **Customer Lookup** (`api/customers/search`, ticket-history), **Dashboard** search, **Customers directory** (source filter "Tiger CRM"), **Customer Profile** (`customer-profile`, Documents tab → `api/customers/{key}/documents`), **Ticket Details** (persisted `CrmBuyer*`), **Collections Receivables/Campaigns** (CRM contact notices, `crm-owners/status`).
* No JavaScript calls CRM or CRM-specific routes.
* **No mobile client** exists in the repository (no MAUI/Flutter/React Native/Xamarin/android/ios). **[Requires Confirmation]** whether any mobile app outside this repo calls TigerCS or CRM.
* `queueing-system/` sends events to TigerCS; the CRM lookup for them happens inside TigerCS (`QueueingEventProcessor`).

---

## 12. Documentation vs. code discrepancies (code is authoritative)

| # | Item | Docs / comment says | Code does |
|---|---|---|---|
| 1 | `GetUnitOwners` published? | `CRM-GetUnitOwners-Contract.md:3`, `Customer-Unit-Linking.md:151`: published and tested | `CrmUnitOwnersHttpGateway.cs:12`, `CollectionsCrmOwnersOptions.cs:11`, `InfrastructureServiceCollectionExtensions.cs:445`: "not published". **[Requires Confirmation]** |
| 2 | Lead status numbers | `CrmBuyerLookupAppService.cs:11-14`: "status 4 = Contract in production" | `CrmSaleEligibility.cs`: Sold=8, Contract=9, Approved=4 (not a sale), Cancelled=6; **name** decides. The buyer lookup applies no status check; Collections does. **[Requires Confirmation]** the authoritative enum. |
| 3 | Ticket creation re-validates CRM ids | `NewTicket.cshtml.cs:163` | No CRM call in `TicketCreationAppService`; a caller can post arbitrary `CrmBuyer*` ids |
| 4 | Document list contract | `CRM-Document-Operations-Requirements.md` (GET, `documents[]`, `UnimplementedCrmDocumentGateway`) | POST `GetCustomerDocuments`, `attachments[]`; class does not exist. Doc is stale. |
| 5 | Unit-details session | `Customer-Unit-Details-API.md` implies `POST /api/verification-sessions` | Only an OTP-proof session is accepted (`CheckProofAsync`) |
| 6 | `CrmLeadId` on send-copy | XML doc: "omitted/blank → verified unit; choose a unit via `choiceKind:Unit`" | Must equal the session's bound lead else 403 `RECORD_OWNERSHIP_MISMATCH`; `choiceKind:"Unit"` never produced |
| 7 | OTP delivery | `CRM-Required-Contracts.md` §2: e-mail only | SMS channel exists for OTP (`Sms-Verification-Channel.md`) |
| 8 | `GetCustomerDocumentFile` | `CRM-Required-Contracts.md` §6: GET `fileUrl` | POST for attachments; `fileUrl` only for UnitLayout (§6a of the same doc is correct) |
| 9 | ADR-0007 `Ticket.Snapshot*` | columns on `Tickets` | separate `TicketRequesterSnapshots` table (legacy path) + `CrmBuyer*` columns |
| 10 | `docs/design/Internal-CRM-API-Contract.md` | CRM must serve GetUnit/SearchUnits/GetContacts | proposed only; never called under Http |
| 11 | Mock-only comments | `CustomerProfileAppService.cs:~29` "Mock-only" | fail-closed under Http |

---

## 13. Dead / unused / planned items

* `SqlCollectionsCrmOwnerStore.ResolveCompaniesAsync` (`:70`) has no caller.
* `src/TigerCS.Api/oldprog.txt` is a stale copy of an old `Program.cs`, not compiled.
* `docs/Genesys/crm-insertion/*` is CRM-side sample code/harness; nothing in TigerCS runs it.
* Planned/unimplemented: GetUnit/SearchUnits/GetUnitContacts HTTP implementation, phone-search contract, tenant/representative document access, WhatsApp delivery.
* `CustomerProfileChange.CrmSync` not wired.

---

## 14. Source index (key files)

`src/TigerCS.Integrations/Modules/CrmIntegration/`: `CrmGatewayOptions.cs`, `CrmGatewaySafety.cs`, `CrmBuyerHttpGateway.cs`, `CrmBuyerLookupHttpContracts.cs`, `CrmUnitDetailsHttpGateway.cs`, `CrmUnitDetailsHttpContracts.cs`, `CrmUnitOwnersHttpGateway.cs`, `CrmDocumentHttpGateway.cs`, `CrmDocumentFileType.cs`, `UnimplementedCrmHttpGateway.cs`, `Mock*.cs`, `IntegrationsServiceCollectionExtensions.cs`.
`src/TigerCS.Application/Modules/`: `CustomerVerification/**`, `CrmDocuments/**`, `GenesysIntegration/**`, `Collections/**`, `Ticketing/Services/CustomerLookupAppService.cs`, `CustomerSearchAppService.cs`, `CustomerProfileAppService.cs`.
`src/TigerCS.Api/Controllers/`: `CrmController`, `GenesysController`, `GenesysVerificationController`, `GenesysDocumentsController`, `CustomerDocumentsController`, `CustomerHistoryController`, `CollectionsUnitsController`, `VerificationSessionsController`.
`src/TigerCS.Infrastructure/`: `Modules/Collections/Sql*`, `BackgroundJobs/*`, EF configurations and migrations `20260827090146_AddCrmBuyerLookupToTickets`, `20261007093644_AddChatbotInactivityAndCrmDocumentCopies`, `AddCustomerOtpVerification`.
`database/collections-receivables/V010–V013*.sql`.
