# New CRM – Integration Requirements for TigerCS (shareable with the CRM development team)

| | |
|---|---|
| **Audience** | New in-house CRM development team |
| **Basis** | TigerCS `main` @ `2949f97e6ce1176b66bdfb326e8a9ff39df94ed7` (2026-12-09), static code review |
| **Companion documents** | `TigerCS-CRM-API-Contracts.md` (exact wire contracts and JSON), `TigerCS-CRM-Current-Integration.md` (how TigerCS uses CRM), `TigerCS-CRM-Migration-and-UAT-Plan.md` |
| **Marking** | **[Requires Confirmation]** = not provable from the TigerCS repository; the CRM team or the business must confirm. No credentials or real customer data appear here. |

## 0. What this document is

TigerCS is the customer-service ticketing platform. It **reads** from the CRM (it never writes). This document lists, requirement by requirement, what the new CRM must provide so that TigerCS keeps working with **no behavioural change**.

### Can TigerCS switch to the new CRM by configuration only?

**Yes, but only if all of the following hold** (otherwise a TigerCS integration adapter or code change is required):

1. The new CRM serves the **same routes** under `{Crm:BaseUrl}/TicketingSystem/*` (§2) with identical request/response shapes.
2. It accepts the **same shared-secret header** `X-SECRET-KEY` (§R-01).
3. It **preserves every existing identifier** (customer, lead, unit, project, attachment) so stored references stay valid (§R-03). *If identifiers change, configuration alone is not enough — see "Identifier impact" in the Migration plan.*
4. Its base URL has no path prefix, or ends with `/` (TigerCS builds relative paths — `TicketingSystem/…` — without a guard; a prefix without trailing slash silently breaks every call).
5. Status/enum semantics match (§R-17).

Configuration changes in that case: `Crm__BaseUrl`, `Crm__SecretKey`, optionally `Crm__DocumentFileHosts__*`, `ConnectionStrings__CrmDatabase`. Nothing else.

**If** the new CRM exposes different routes, payload shapes, auth (e.g. OAuth/JWT) or different identifiers, **a code change in TigerCS is required**: new/adapted `ICrmBuyerLookupGateway`, `ICrmUnitDetailsGateway`, `ICrmDocumentGateway`, `ICrmUnitOwnersGateway` HTTP implementations (the ports are interfaces under `src/TigerCS.Application`; implementations live in `src/TigerCS.Integrations/Modules/CrmIntegration`) and, for identifier changes, a data remapping migration. A thin adapter placed in front of the new CRM that presents the legacy contract is the lowest-risk alternative (§7).

## 1. Priority legend

| Priority | Meaning |
|---|---|
| **Critical** | Without it, core customer-service flows (ticket creation by phone, Genesys identification) stop or return wrong data |
| **High** | Without it a shipped feature is unavailable or degraded for customers (documents, OTP, Collections contacts) |
| **Medium** | Degrades gracefully to "not recorded"; no customer-visible outage |
| **Low** | Optional / planned / not consumed today |

## 2. Requirements matrix

Notation: TigerCS dependency lists the exposed API/screen. "Contract" points to a section of `TigerCS-CRM-API-Contracts.md`.

| ID | Required capability | Existing contract | Input → Output | Business rules | Dependent TigerCS functionality | Priority | Compatibility requirements | Acceptance criteria |
|---|---|---|---|---|---|---|---|---|
| **R-01** | Server-to-server authentication | Header `X-SECRET-KEY: <shared secret>` on every call | Request header → 401 JSON on failure | Wrong/missing secret ⇒ **HTTP 401 with JSON body**, never 302 to a login page or 200 HTML. Secret is rotatable without code change. Secret never in URL/query | All CRM calls | **Critical** | Same header name and semantics; if a different scheme is chosen TigerCS needs a code change in all four gateways | (a) valid secret ⇒ 200; (b) wrong/missing ⇒ 401 + JSON `{success:false,message}`; (c) no redirect issued |
| **R-02** | **Buyer lookup by mobile** (A1) | `GET /TicketingSystem/GetBuyerByPhone?phoneNumber=` — Contract A1 | phone → `{success, found, message, buyers[{customer{customerId,fullNameEnglish,fullNameArabic,mobileNumber,email}, units[{leadId,leadStatus,leadStatusName,unitId,unitNumber,unitStatus,unitType,floorNumber,projectId,projectName,projectArabicName,customerType,customerTypeName,projectCode}]}]}` | Only **buyers** (`customerType=1`) with leads in a **sale state** (Sold/Contract, not Cancelled/Approved) are returned; one phone ⇒ exactly **one** customer; `unitId>0`; flexible phone formats match the same customer | New Ticket, customer search/profile, Genesys lookup/OTP/documents/unit-details, Collections link, ticket transfer | **Critical** | Field names (camelCase), types (ints for ids), null-tolerance exactly as A1; `found:false` as 200 or 404 | Test matrix §R-02-T (below) passes against TigerCS contract tests |
| **R-03** | **Identifier stability** | CRM `customerId`, `leadId`, `unitId`, `projectId` (int) and `attachmentId` (numeric) are stored in TigerCS tables and replayed by Genesys | — | Every existing id **must keep its meaning**; ids are immutable; never reused for a different entity; new CRM must expose the **legacy id** even if it uses new internal keys | all stored history (`Tickets`, `VerificationSessions`, `CustomerOtpChallenges`, `CrmDocumentDeliveryRequests`, `CustomerProfileOverrides`, Collections tables) | **Critical** | int32 range; stable across calls | Reconciliation report: 100% of ids referenced by TigerCS exist in new CRM and describe the same customer/lead/unit/project (see Migration plan §3) |
| **R-04** | **Phone uniqueness and matching** | A phone maps to one customer | — | A phone belonging to ≥2 distinct `customerId` is a data defect: TigerCS refuses to pick (`AmbiguousCustomerMatch`); deliver data-quality report of duplicates before go-live | all phone-based flows | **Critical** | Same matching rule as legacy **[Requires Confirmation]** (normalisation of `+971…`, `00971…`, `05…`) | Duplicate-phone report = 0 for buyers with active leads, or agreed exceptions |
| **R-05** | **Customer e-mail and mobile quality** | `customer.email`, `customer.mobileNumber` | — | E-mail is the **only OTP/document destination for e-mail channel** and must be the customer's own current address; mobile 8–15 digits for SMS OTP; missing ⇒ TigerCS returns `NO_EMAIL_ON_RECORD`/`NO_MOBILE_ON_RECORD` | Genesys OTP and document copy | **High** | Valid RFC-style e-mail, ≤254 chars | Sample of 100 migrated buyers: e-mail/mobile match legacy |
| **R-06** | **Customer documents list** (A4) | `POST /TicketingSystem/GetCustomerDocuments` body `{"CustomerID","LeadID","DocumentType"}` | → `{customerId, leadId, selectionRequired, attachments[{attachmentId, fileUrl, name}]}` | `DocumentType` ∈ `ReservationForm`(type 4), `TigerContract`(5), `RegistrationReceipt`(6), `Layout`. **Response must echo the request `customerId`/`leadId`** (else refused). Return only documents belonging to that customer **and** lead. Unknown ⇒ 404 or empty list. `selectionRequired=true` when several match | Genesys `send-copy`, agent Documents tab | **High** | PascalCase request keys; `attachmentId` numeric; names should carry file names | Contract tests + cross-customer isolation test (customer B's lead returns nothing for customer A) |
| **R-07** | **Document download** (A5) | `POST /TicketingSystem/GetCustomerDocumentFile` `{"CustomerID","LeadID","DocumentType","AttachmentId":number}` | → `200` raw PDF bytes | Re-check attachment belongs to customer+lead+type, else **404** (same as unknown). `Content-Type` not `text/html`; complete PDF (`%PDF-`…`%%EOF`); ≤10 MB; send `X-Content-SHA256` (hex) recommended; **no redirects** | Genesys `send-copy`, agent send | **High** | Streaming bytes, not base64/JSON | Download of each type equals stored bytes; SHA-256 header matches; 404 for foreign attachment |
| **R-08** | **Unit-layout file reachability** (A5b) | `fileUrl` for `Layout` is fetched via GET from CRM origin (secret sent) or an allow-listed https host (anonymous) | — | Either serve it under the CRM origin honouring `X-SECRET-KEY`, or host on an https storage host and provide it in `Crm:DocumentFileHosts`; signed/unguessable URLs only; valid ≥ several minutes | Genesys document type `UnitLayout` | **Medium** | `fileUrl` may be relative, `/x`, `~/x` or absolute https | Layout PDF/image of a sample unit downloads and is accepted as a recognised type |
| **R-09** | **Unit details enrichment** (A2) | `GET /TicketingSystem/GetUnitDetails?customerId=&unitId=[&leadId=][&includeSale=true]` | → `{success, found, message, unit{unitTypeName,towerName,bedrooms,area,areaUnit,parking[],expectedHandoverDate,actualHandoverDate,project{…},sale{…}}}` | Unit must belong to the customer. **`sale` only when `includeSale=true`** and `sale.leadId == requested leadId`; sold price = the customer's actual price, not list price; amounts `0` genuine; missing = null (never defaults, e.g. studio ≠ 0 bedrooms); dates ISO `yyyy-MM-dd`; no sentinel dates | Genesys `unit-details` | **Medium** (degrades to nulls; sale data is customer-sensitive, delivered only after OTP proof) | 404 acceptable for "not available" | Field-by-field mapping signed off (`docs/Genesys/CRM-GetUnitDetails-Field-Mapping.md`) |
| **R-10** | **Bulk owner feed** (A3) | `GET /TicketingSystem/GetUnitOwners?page=&pageSize=` | → `{success,message,total,owners[{leadId,leadStatus,leadStatusName,customerType,customerId,fullNameEnglish,fullNameArabic,mobileNumber,email,unitId,unitNumber,projectId,projectCode,projectName}]}` | Stable ordering; page shorter than `pageSize` ends load; `pageSize` up to 5000 within 120 s; **only Sold/Contract leads, buyers, no cancelled owners**; one row per (lead, customer); `projectCode`+`unitNumber` = PACT unit code (`TP140-101`); `projectName` = tower name; names/phones/e-mails as stored | Collections Receivables, Campaigns, Review, Genesys dispatch contact selection | **High** (Collections only; disabled in Production config today) | Full set must be fetchable in ≤500 pages | Full export reconciles to CRM row counts; `total` consistent; no duplicates across pages; sample units match PACT codes |
| **R-11** | **Project code** | `projectCode` in A1 (optional member) and A3 | — | `TP`+digits (or digits) PACT tower code; used with `unitNumber` for PACT unit code; **never** derive from `projectId`; no `*` or `0` unit numbers | Collections link, ticket tower routing | **High** | Include `projectCode` in A1 units as well as A3 | 100% of active projects have a code; mapping to PACT towers reviewed |
| **R-12** | **Error/envelope conventions** | see API-Contracts Part D | — | JSON camelCase; `success` always present; 400 JSON on invalid input; 5xx/503 on outage; do **not** return 200 HTML on errors | all | **Critical** | — | Negative-test pack (401, 400, 404, 500, timeout) behaves as contract |
| **R-13** | **Latency and capacity** | TigerCS timeouts: A1/A2 15 s, A4/A5 30 s, A3 120 s/page; no retry | — | Target p95 **< 3 s** for A1/A2, < 10 s A4/A5 (legacy docs ask "well under 10 s"); peak concurrent lookups to be agreed **[Requires Confirmation]** | Call-centre screen pops (synchronous) | **High** | — | Load test at agreed peak meets targets |
| **R-14** | **Transport and routing** | Single `{Crm:BaseUrl}` host (committed `https://tigercrm.tigergroup.ae:8014`); relative paths | — | HTTPS with certificate trusted by TigerCS servers; routes at host root or base URL ending `/`; IP/network allow-listing for TigerCS API servers (and Collections job host) | all | **Critical** | — | `curl`-equivalent from TigerCS servers succeeds for each route |
| **R-15** | **Lead-status and customer-type semantics** | Sold=8, Contract=9, Approved=4 (not a sale), Cancelled=6, buyer customerType=1 (Collections doc) — vs. a code comment "4 = Contract in production" | — | Provide the authoritative enum table and confirm that A1 filters to sale states itself (TigerCS does not re-filter) | A1, A3, Collections eligibility | **Critical** | Always send `leadStatusName` | Signed-off enum table; contract test with cancelled/approved leads proves exclusion |
| **R-16** | **Test environment and data** | UAT uses its own CRM | — | Non-production CRM instance with synthetic buyers: single unit, many units, no e-mail, no mobile, duplicate phone, cancelled lead, tenant (customerType≠1), multi-document, no documents, foreign attachment, large PDF (~10 MB) | UAT of Genesys flows | **High** | — | Dataset delivered with documented ids |
| **R-17** | Secret rotation & environments | `Crm__SecretKey` per environment | — | Separate secrets for UAT/Prod; rotation procedure; the legacy secret appears in git history per TigerCS docs (`docs/system/12-configuration-reference.md:20`) so a **new** secret must be issued **[Requires Confirmation]** | all | **High** | — | Rotation rehearsed |
| **R-18** | Direct DB read replacement (A6) | `tblPayment` ⨝ `tblLead` (`Type IN (2,3)`, `Status != 6`) via `ConnectionStrings:CrmDatabase` | — | Only needed if `CollectionsSource:PactReceivables:ApplyLegacyExclusions=true` in Production **[Requires Confirmation]**. Provide a read-only SQL view with the same columns or an API (TigerCS change) | Collections down-payment exclusion | **Low** (unless enabled) | — | Decision recorded |
| **R-19** | Sales agent / customer owner data | **not consumed by TigerCS today** | — | Do **not** build unless the business asks; TigerCS has no field for it | — | **Low** | — | Written confirmation that it is out of scope |
| **R-20** | Unit by id / unit search / unit contacts / phone search | Proposed only (API-Contracts Part C); TigerCS fails closed | — | Optional future capability for tenants/representatives and unit-number lookup; if built, follow the proposed shapes | `GET /api/crm/units/*` (always 502 today), New Ticket intake lookup CRM leg | **Low** | TigerCS code change required to consume | Decision recorded |
| **R-21** | Observability | none contractual | — | Provide per-route request id / log correlation and a health/ping route (none exists today) so TigerCS can monitor | operations | **Medium** | optional `X-Request-Id` | Dashboard/alerts agreed |

### R-02-T – Minimum test matrix for the buyer lookup

| # | Scenario | Expected |
|---|---|---|
| 1 | Known buyer, 1 unit | 200, 1 buyer, 1 unit, all fields typed as contract |
| 2 | Known buyer, 5 units across projects | all 5 units, each with own `leadId` |
| 3 | Unknown phone | `found:false` (or 404) |
| 4 | Phone in `+971`, `00971`, `05` forms | same customer |
| 5 | Phone shared by two customers | **data defect** — must not occur; if it does TigerCS returns ambiguous |
| 6 | Customer with cancelled lead only | no unit (or no customer) |
| 7 | Tenant / representative record | not returned (customerType≠1 is dropped anyway) |
| 8 | Customer with no e-mail | `email:null`, other fields intact |
| 9 | Wrong secret | 401 JSON |
| 10 | Unit with `unitId:0` | must not be sent as a real unit |
| 11 | Arabic-only name | `fullNameEnglish:null`, Arabic present |
| 12 | Response time | < 3 s p95 |

## 3. Data mapping

"Existing CRM field" shows what the **legacy** CRM exposes in the JSON that TigerCS consumes, plus underlying table/column names where the repository confirms them (`docs/Collections/CRM-GetUnitOwners-Contract.md:3`, `…Schema-Requirements.md`). Column names not in the repository are marked **[Requires Confirmation]**.

| Field (TigerCS meaning) | Existing CRM field (JSON · DB) | Data type | Required | Business rule | New CRM requirement |
|---|---|---|---|---|---|
| **CustomerId** | `customer.customerId`, `owners[].customerId` · `tblCustomers` key / `tblLeadCustomers.CustomerID` | int32 | **Yes** | Immutable CRM customer key; stored on tickets, sessions, OTP, deliveries, profiles (`crm:{id}`) | Preserve legacy values; never reuse; unique per person |
| **LeadId** | `units[].leadId`, `owners[].leadId` · `tblLead(s).ID`, `tblLeadCustomers.LeadID` | int32 | **Yes** | One lead = one sale/booking of a unit; binds OTP session, documents, sale details; booking reference shown to Genesys is `LeadId` | Preserve; one customer may have many leads |
| **UnitId** | `units[].unitId`, `owners[].unitId` · `tblUnits.ID`, `tblLeadCustomers.UnitID` | int32 > 0 | **Yes** | `0` = "no unit" placeholder and is dropped; used as `crmUnitId` (string) and `UnitRef = crm:{unitId}` | Preserve; > 0 |
| **UnitNumber** | `units[].unitNumber` · `tblUnits.Number` | string ≤50 | **Yes** (non-blank for OTP) | Display and PACT unit code part; `*` suffix/inclusion = cancelled apartment (excluded from Collections) | Preserve exact text incl. suffixes (`902-B`) |
| **UnitCode** (derived, not sent) | computed `projectCode + "-" + unitNumber`, normalised upper-case, one `TP` prefix | string | derived | Equals PACT unit code (`TP140-101`); null if project code isn't TP+digits/digits or unit blank/`*`/`0` | Provide correct `projectCode` and `unitNumber` so derivation matches PACT |
| **ProjectId** | `units[].projectId` · `tblUnits.ProjectID`, `tblProjects.ID` | int32 | **Yes** | Stored on tickets (`CrmBuyerProjectId`); key of `CollectionsCrmProjectMap` | Preserve |
| **ProjectCode** | `units[].projectCode`, `owners[].projectCode` · `tblProjects.Code` | string | **Yes for Collections / recommended in A1** | `TP`+digits or digits; one project may legally have exactly one code for the fallback map | Provide for every project |
| **ProjectName / ProjectArabicName** | `projectName`, `projectArabicName` · `tblProjects.Name`, `.ArabicName` | string ≤200 | recommended | Name snapshot on ticket; tower name source in Collections | Preserve spelling (name is a lookup key in the ticket UI project catalog) |
| **OwnerId** | **no counterpart in code** | — | — | TigerCS has no "owner id" or sales-agent field. "Owner" = the buyer (`customerId` with `customerType=1`) | Out of scope unless business states otherwise **[Requires Confirmation]** |
| **CustomerType** | `units[].customerType` (+`customerTypeName`), `owners[].customerType` · `tblLeadCustomers.CustomerType` | int | **Yes** | Only `1` = Buyer accepted everywhere; tenants/representatives ignored | Same code `1` for buyer |
| **LeadStatus** | `leadStatus`, `leadStatusName` · `tblLead(s).Status` | int + string | **Yes** | Sold=8, Contract=9 eligible; Approved=4, Cancelled=6 not; **name decides** in Collections (contains "cancel" ⇒ refused); buyer lookup trusts CRM filtering | Provide authoritative enum; always send name |
| **UnitStatus** | `units[].unitStatus` · `tblUnits` status column **[Requires Confirmation]** | int | yes (not stored) | Displayed only; mock uses 3 | Preserve codes |
| **UnitType** | `units[].unitType` (numeric); label from `GetUnitDetails.unitTypeName` | int / string | yes | Numeric only in lookup | Preserve codes; label in A2 |
| **FloorNumber** | `units[].floorNumber` | int? | no | | Preserve |
| **Customer names** | `fullNameEnglish`, `fullNameArabic` · `tblCustomers.FullNameEnglish/FullNameArabic` | string | recommended | EN preferred, else AR | Preserve |
| **Mobile** | `mobileNumber` · `tblCustomers.MobileNumber` | string | recommended | Lookup key and SMS OTP destination; normalised to E.164 by TigerCS | Preserve; unique per customer |
| **E-mail** | `email` · `tblCustomers.Email` | string | **required for e-mail OTP/documents** | Sole destination; never caller-supplied | Preserve |
| **DocumentId** | `attachments[].attachmentId` · attachment table **[Requires Confirmation]**; type numbers 4/5/6 | int/long (as string in TigerCS: `CrmRecordId` nvarchar(100)) | **Yes** | Opaque id; for layouts TigerCS synthesises `LAYOUT-{leadId}[-n]` (no CRM id) | Preserve ids and numeric type; attachments stay attached to same (customer, lead) |
| **DocumentType** | request `DocumentType` strings `ReservationForm`, `TigerContract`, `RegistrationReceipt`, `Layout` | string | **Yes** | TigerCS public names Contract/ReservationForm/UnitLayout/RegistrationReceipt map to these | Accept the four strings verbatim |
| **Document name / URL** | `attachments[].name`, `fileUrl` | string | name recommended; URL required for Layout | URL never exposed to callers | See R-07/R-08 |
| **Sale price / registration cost / currency** | `unit.sale.soldPrice`, `registrationCost`, `currency` | decimal, decimal, ISO-4217 | optional | only with `includeSale=true`; `sale.leadId` must equal requested lead | See R-09 |
| **Handover / completion dates** | `expectedHandoverDate`, `actualHandoverDate`, `expectedCompletionDate`, `actualCompletionDate` | ISO date string | optional | invalid or ≤1900 ⇒ ignored | ISO format, no sentinels |

## 4. Open questions for the new CRM team

1. Will legacy `customerId`, `leadId`, `unitId`, `projectId`, `attachmentId` be preserved? If not, what is the crosswalk delivery format and date? (Decides config-only vs. remap.)
2. Will the new CRM host `/TicketingSystem/*` routes with the legacy contract, or will it publish its own API (then TigerCS adapter work is required)?
3. Authentication method for the new CRM (shared secret acceptable?). Secret issuance and rotation owner.
4. Authoritative lead-status and customer-type enumerations; does the buyer lookup filter to Sold/Contract itself?
5. Phone matching/normalisation rules; are duplicate phones across customers possible?
6. Are `GetUnitDetails` (incl. sale block), `GetCustomerDocuments`, `GetCustomerDocumentFile` and `GetUnitOwners` currently deployed in the legacy CRM? (TigerCS docs contradict each other.)
7. Where do attachments live, how are `fileUrl` values formed, can the file route validate `X-SECRET-KEY`?
8. Is the CRM database (`tblPayment`, `tblLead`) accessed by TigerCS Collections in Production, and what replaces it?
9. Expected peak request rate, SLA, maintenance windows, IP allow-listing process.
10. Is there a sales-agent / customer-owner concept the business expects TigerCS to show? (None implemented.)
11. Will tenants and authorised representatives ever be supported (then GetUnit/GetUnitContacts/SearchUnits shapes in API-Contracts Part C apply)?
12. Staging/UAT environment and synthetic dataset (R-16).

## 5. Deliverables expected from the CRM team

See the checklist in `TigerCS-CRM-Migration-and-UAT-Plan.md` §9.
