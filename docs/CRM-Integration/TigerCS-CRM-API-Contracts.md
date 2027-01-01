# TigerCS – CRM API Contracts (Wire-Level)

| | |
|---|---|
| **Reviewed commit** | `main` @ `2949f97e6ce1176b66bdfb326e8a9ff39df94ed7` (2026-12-09) |
| **Scope** | Part A: every API **TigerCS calls on the CRM** (consumed). Part B: APIs **TigerCS exposes** that depend on CRM (to be kept stable). Part C: CRM-facing operations that exist only as proposals. |
| **Rules** | Derived from source code. JSON samples are synthetic (`example.com`, invented ids). Where a sample is built from DTO definitions rather than a real CRM capture it is marked *constructed*. **[Requires Confirmation]** = not provable from the repository. |

**Conventions common to all CRM calls**

* Base: `{Crm:BaseUrl}` (committed value `https://tigercrm.tigergroup.ae:8014`). Paths are relative `TicketingSystem/<Action>`.
* Auth: header `X-SECRET-KEY: <shared secret>` (value from `Crm:SecretKey`; **never** put a real value in documentation or tickets). No cookies, no bearer token, no user context.
* JSON property matching is **case-insensitive** on the TigerCS side (`PropertyNameCaseInsensitive = true`); CRM returns camelCase. Requests to the document routes use the exact PascalCase names shown.
* Unknown extra JSON members are ignored. Missing optional members become null.
* TigerCS performs **no retries**. Timeouts: buyer 15 s, unit details 15 s, documents 30 s, owners 120 s.
* Dates in `GetUnitDetails` are strings; only ISO `yyyy-MM-dd` (optionally followed by time) with year > 1900 are accepted, anything else is treated as "not recorded".

---

# Part A – APIs consumed from the existing CRM

## A1. GetBuyerByPhone

| Item | Value |
|---|---|
| Business purpose | Identify a CRM **buyer** by mobile number and list the units (leads) they own. The foundation of every customer flow. |
| Base URL key | `Crm:BaseUrl` |
| Endpoint | `GET /TicketingSystem/GetBuyerByPhone?phoneNumber={string}` |
| Auth | `X-SECRET-KEY` |
| Required headers | `X-SECRET-KEY` only |
| Query | `phoneNumber` (required, URL-escaped). **Format sent:** exactly as the caller supplied it; document copy sends `"+" + digits`, Genesys sends the normalised telephony address, New Ticket sends what the agent typed. CRM must therefore match flexible formats (`+971…`, `971…`, `00971…`, `05…`) **[Requires Confirmation]** of the legacy matching rule. |
| Pagination / sort | none |
| Timeout / retry | 15 s / none |
| Consuming code | `CrmBuyerHttpGateway.GetBuyerByPhoneAsync` (`src/TigerCS.Integrations/Modules/CrmIntegration/CrmBuyerHttpGateway.cs:50`; request `:65`; status switch `:101-117`; parse `:121-`), `CrmBuyerLookupAppService` (`src/TigerCS.Application/Modules/CustomerVerification/Services/CrmBuyerLookupAppService.cs:62-120`) |
| Wire DTOs | `CrmBuyerLookupHttpContracts.cs:12-33` |
| Screens / APIs | New Ticket, Customer Lookup/Search, Customer Profile, Customer Documents tab, Genesys customer lookup / unit-details / OTP / document copy, Collections customer lookup and ticket transfer |

### Request example

```http
GET /TicketingSystem/GetBuyerByPhone?phoneNumber=%2B971500000001 HTTP/1.1
Host: crm.example.test
X-SECRET-KEY: <redacted>
```

### Response 200 – found (derived from `docs/Genesys/crm-contracts/get-buyer-by-phone.200.json`, synthetic)

```json
{
  "success": true,
  "found": true,
  "message": "Buyer found successfully.",
  "buyers": [
    {
      "customer": {
        "customerId": 9001,
        "fullNameEnglish": "Test Customer",
        "fullNameArabic": "عميل تجريبي",
        "mobileNumber": "+971500000001",
        "email": "customer@example.com"
      },
      "units": [
        {
          "leadId": 12345, "leadStatus": 8, "leadStatusName": "Sold",
          "unitId": 1101, "unitNumber": "1205", "unitStatus": 3, "unitType": 2, "floorNumber": 12,
          "projectId": 79, "projectName": "Tiger Sky Tower", "projectArabicName": null,
          "customerType": 1, "customerTypeName": "Buyer",
          "projectCode": "TP140"
        }
      ]
    }
  ]
}
```

### Response 200 – not found

```json
{ "success": true, "found": false, "message": "No buyer found.", "buyers": [] }
```

(HTTP 404 is also treated as not found.)

### Fields

| Path | Type | Required (TigerCS) | Rule |
|---|---|---|---|
| `success` | bool | yes | `false` or body not parseable ⇒ treated as *InvalidResponse* |
| `found` | bool | yes | `false`, or empty `buyers` ⇒ NotFound |
| `message` | string? | no | passed through |
| `buyers[]` | array | yes when found | Entries without `customer` are dropped. **A phone must belong to exactly one distinct `customerId`**; several entries with the same `customerId` are merged (units de-duplicated by `unitId`); two different ids ⇒ `AmbiguousCustomerMatch`, nothing selected |
| `customer.customerId` | **int** | **yes** | CRM customer identifier; stored in TigerCS (§ migration) |
| `customer.fullNameEnglish` / `fullNameArabic` | string? | no | display; either/or used for names |
| `customer.mobileNumber` | string? | recommended | used for OTP SMS and as the contact channel; OTP SMS requires 8–15 digits |
| `customer.email` | string? | **required for document delivery and e-mail OTP** | destination of OTP codes and documents; ≤254 chars, one `@`, dot after it. **Must be the customer's own current address** |
| `units[]` | array | no | null/missing = "no units" |
| `units[].leadId` | **int** | yes | CRM lead; binds sessions, documents, sales |
| `units[].leadStatus` | int | yes | not re-validated by TigerCS buyer lookup; **CRM must only return Sold/Contract-eligible leads** (see rule below) |
| `units[].leadStatusName` | string? | recommended | shown in UI; for Collections, **name decides eligibility** (`Sold`/`Contract`, never containing "cancel") |
| `units[].unitId` | **int** | yes, **must be > 0** | `0` or negative is treated as "no unit" and dropped |
| `units[].unitNumber` | string? | **must be non-empty for OTP/documents** | units with blank number are not offered for OTP |
| `units[].unitStatus` | int | yes | stored nowhere; displayed/ignored |
| `units[].unitType` | int | yes | numeric code only; label comes from `GetUnitDetails.unitTypeName` |
| `units[].floorNumber` | int? | no | |
| `units[].projectId` | **int** | yes | stored on tickets; used by Collections project map |
| `units[].projectName` / `projectArabicName` | string? | recommended | stored on tickets (name snapshot) |
| `units[].customerType` | int | yes | **only `1` (Buyer) is accepted**; other values dropped |
| `units[].customerTypeName` | string? | no | display |
| `units[].projectCode` | string? | recommended | PACT tower code (`TP140` or `140`); with `unitNumber` forms the PACT unit code `TP140-1205` (`CrmUnitCode.From`, requires `TP`+digits or digits; rejects `*`/`0`). Never derived from `projectId` |

### Status handling

| CRM response | TigerCS outcome |
|---|---|
| 200 + valid body | Success / NotFound / Ambiguous after post-processing |
| 200 + `success:false`, malformed or non-JSON | `InvalidResponse` |
| 401 | `Unauthorized` (configuration problem, **not** "not found") |
| 404 | NotFound |
| 400 | `InvalidResponse` (RejectedRequest) |
| other (e.g. 500/503), timeout, DNS, no base URL, no secret | `Unavailable` |

Failure kinds recorded: `TimedOut, Unreachable, NotConfigured, Unauthorized, RejectedRequest, UnexpectedStatus, MalformedResponse, UnexpectedError`.

**Eligibility rule (business):** TigerCS accepts whatever CRM returns, filtering only `customerType==1` and `unitId>0`; therefore the CRM implementation must itself return only units whose lead is in a sale state (Sold/Contract) — "exactly as CRM itself already filters" (`ICrmBuyerLookupGateway.cs:5-12`). **[Requires Confirmation]** the exact status codes (see conflicts in the Current-Integration doc §12).

---

## A2. GetUnitDetails

| Item | Value |
|---|---|
| Business purpose | Customer-facing unit and project facts the buyer lookup lacks (tower, bedrooms, area, parking, handover and completion dates, project description/amenities) and, when proof is valid, the sale price and registration cost. |
| Endpoint | `GET /TicketingSystem/GetUnitDetails?customerId={int}&unitId={int}[&leadId={int}][&includeSale=true]` |
| Auth / headers | `X-SECRET-KEY` |
| Query | `customerId` (required), `unitId` (required), `leadId` (sent when known), `includeSale=true` (sent **only** when the caller holds a valid OTP proof; otherwise the parameter is absent and CRM must not return sale data) |
| Timeout / retry | 15 s / none |
| Consumer | `CrmUnitDetailsHttpGateway.GetUnitDetailsAsync` (`CrmUnitDetailsHttpGateway.cs:38`, URL `:48-53`), `GenesysCustomerUnitDetailsAppService` (`src/TigerCS.Application/Modules/GenesysIntegration/Services/GenesysCustomerUnitDetailsAppService.cs:84-292`) |
| Exposed API | `POST /api/genesys/customers/unit-details` |
| Status | **Proposed contract, not verified against a deployed CRM** (`CrmUnitDetailsHttpContracts.cs:3-11`). CRM-side spec: `docs/Genesys/CRM-GetUnitDetails-Implementation-Spec.md`, `…Field-Mapping.md`; sample code `docs/Genesys/crm-insertion/TicketingSystemController.GetUnitDetails.cs` ("written but not compiled" at the time). **[Requires Confirmation]** |

### Request

```http
GET /TicketingSystem/GetUnitDetails?customerId=9001&unitId=1101&leadId=12345&includeSale=true HTTP/1.1
X-SECRET-KEY: <redacted>
```

### Response 200 (*constructed* from `CrmUnitDetailsHttpContracts.cs:12-43` and the Mock fixture shape)

```json
{
  "success": true,
  "found": true,
  "message": null,
  "unit": {
    "unitTypeName": "Apartment",
    "towerName": "Tower A",
    "bedrooms": 2,
    "area": 1250.5,
    "areaUnit": "sqft",
    "parking": [ { "number": "P-114", "level": "P1", "type": "Covered" } ],
    "expectedHandoverDate": "2027-06-30",
    "actualHandoverDate": null,
    "project": {
      "address": "Dubai, UAE",
      "status": "Under construction",
      "expectedHandoverDate": "2027-06-30",
      "actualHandoverDate": null,
      "description": "Customer-facing description",
      "amenities": ["Pool", "Gym"],
      "completionPercentage": 62.5,
      "expectedCompletionDate": "2027-03-31",
      "actualCompletionDate": null
    },
    "sale": { "leadId": 12345, "soldPrice": 1850000.00, "registrationCost": 74000.00, "currency": "AED" }
  }
}
```

Not found: `{ "success": true, "found": false, "message": null, "unit": null }` or HTTP **404** (both ⇒ `NotAvailable`, all enrichment fields null — shipping ahead of CRM is safe).

### Fields and rules

| Path | Type | Rule |
|---|---|---|
| `unit.unitTypeName`, `towerName`, `areaUnit` | string? | trimmed; blank ⇒ null |
| `unit.bedrooms` | int? | null = not recorded (a studio is **not** assumed 0) |
| `unit.area` | decimal? | with `areaUnit` (never assumed) |
| `unit.parking[]` | array? | null = not recorded; empty list only when CRM says "none" |
| `unit.expectedHandoverDate` / `actualHandoverDate` | string (ISO date) | unit-level; invalid ⇒ null |
| `unit.project.*` | | project-level; `completionPercentage` must be 0–100 else null (0 is genuine) |
| `unit.sale` | object | **only when `includeSale=true`**. `soldPrice`/`registrationCost`: amounts, 0 is genuine, negative ⇒ null; `currency` ISO-4217 or null (never assumed). **`sale.leadId` must equal the requested `leadId`; TigerCS discards the sale otherwise** |

Handover-date source reported to Genesys: `Unit` if any unit-level date exists, else `Project`, else null.

Status handling: 200 valid ⇒ Found/NotAvailable; 404 ⇒ NotAvailable; timeout, DNS, 401, 400, 5xx, unreadable body, `success:false`, missing secret ⇒ `Unavailable` (Genesys sees `detailsStatus:"Unavailable"`, HTTP 200).

---

## A3. GetUnitOwners (bulk owner feed)

| Item | Value |
|---|---|
| Business purpose | Link every Collections unit (PACT unit code `TP140-101`) to its CRM buyer for contact details and to resolve tower names/companies. Loaded hourly into a local copy. |
| Endpoint | `GET /TicketingSystem/GetUnitOwners?page={int}&pageSize={int}` |
| Auth / headers | `X-SECRET-KEY` |
| Pagination | `page` starts at 1; `pageSize` default 1000, clamped 10–5000; **stable order required** (e.g. by `leadId`); loop ends on a page shorter than `pageSize`; `total` is returned but **ignored**; abort with failure after `MaxPages` (500) |
| Filtering/sorting | none requested; CRM must pre-filter (below) |
| Timeout / retry | 120 s per page / none (whole run aborts on any failing page; previous data kept) |
| Consumer | `CrmUnitOwnersHttpGateway.GetPageAsync` (`CrmUnitOwnersHttpGateway.cs:19-49`), `CollectionsCrmOwnersRefreshService.RefreshAsync` (`src/TigerCS.Application/Modules/Collections/Services/CollectionsCrmOwnersRefreshService.cs:28-131`) |
| Contract doc | `docs/Collections/CRM-GetUnitOwners-Contract.md`, `…Schema-Requirements.md` |
| Status | Docs: "implemented in CRM and tested, total=10086". Gateway/option comments: "CRM does not publish yet". **[Requires Confirmation]** |

### Request / response (synthetic)

```http
GET /TicketingSystem/GetUnitOwners?page=1&pageSize=1000 HTTP/1.1
X-SECRET-KEY: <redacted>
```

```json
{
  "success": true,
  "message": null,
  "total": 2,
  "owners": [
    { "leadId": 12345, "leadStatus": 8, "leadStatusName": "Sold", "customerType": 1, "customerId": 9001,
      "fullNameEnglish": "Test Customer", "fullNameArabic": null,
      "mobileNumber": "+971500000001", "email": "customer@example.com",
      "unitId": 1101, "unitNumber": "101", "projectId": 79, "projectCode": "TP140", "projectName": "Tiger Sky Tower" }
  ]
}
```

| Field | Type | Required | Rule |
|---|---|---|---|
| `success` | bool | yes | false ⇒ InvalidResponse, run fails |
| `owners[]` | array | yes (non-null) | |
| `leadId, leadStatus, customerType, customerId, unitId, projectId` | int | yes | non-nullable in wire DTO (a null/absent value deserialises to 0) |
| `leadStatusName` | string? | strongly recommended | **decides** sale eligibility: must equal `Sold` or `Contract` (case-insensitive) and not contain "cancel". If absent, numeric fallback `EligibleLeadStatuses=[8,9]` |
| `customerType` | int | yes | only `1` (Buyer) kept |
| `fullNameEnglish/Arabic`, `mobileNumber`, `email` | string? | recommended | stored raw plus normalised (E.164 phone, lower-case e-mail); empty allowed; English name preferred, else Arabic |
| `unitNumber` | string? | yes | `projectCode + "-" + unitNumber` must equal PACT unit code; `*` (cancelled apartment) or all-zero rejected |
| `projectCode` | string? | yes | `tblProjects.Code` (`TP140`). If absent, filled from the verified project map only when that project has exactly one code, else row rejected `NoProjectCode` |
| `projectName` | string? | yes | tower display name source when `CollectionsTowers` has no real name; two different names for one tower ⇒ no name |
| one row per (lead, customer) | — | — | a unit with several qualifying customers is flagged *needs review*; a cancelled former owner must not appear |

Status handling: not configured ⇒ NotConfigured; 401 ⇒ Unauthorized; any non-200 (incl. 404) ⇒ Unavailable ("is GetUnitOwners published?"); malformed/`success:false`/null `owners` ⇒ InvalidResponse. Each fails the whole run; previous data stays.

Rejected-row reasons recorded: `NotBuyer, NotSoldOrContractOrCancelled, NoProjectCode, NoUnitNumber, UnitZeroOrCancelled`.

---

## A4. GetCustomerDocuments

| Item | Value |
|---|---|
| Business purpose | List the documents CRM holds of a type for a verified customer + lead. |
| Endpoint | `POST /TicketingSystem/GetCustomerDocuments` (`Content-Type: application/json`) |
| Auth | `X-SECRET-KEY` |
| Timeout / retry | 30 s / none (callers retry using the same `Idempotency-Key`) |
| Consumer | `CrmDocumentHttpGateway.ListAsync` (`CrmDocumentHttpGateway.cs:69-94`, parse `:238-309`), `CrmDocumentTypeMapping` (`src/TigerCS.Application/Modules/CrmDocuments/CrmDocumentTypeMapping.cs`) |
| Status | **[Requires Confirmation]** CRM deployed; feature flag `CrmDocuments:Enabled=false` |

### Request

```json
{ "CustomerID": 9001, "LeadID": 12345, "DocumentType": "TigerContract" }
```

`DocumentType` values sent: `ReservationForm` (CRM attachment type 4), `TigerContract` (5), `RegistrationReceipt` (6), `Layout` (unit plan; no attachment type).

### Response 200 (`docs/Genesys/crm-contracts/get-customer-documents.200.json`, synthetic)

```json
{
  "customerId": 9001,
  "leadId": 12345,
  "count": 2,
  "selectionRequired": true,
  "attachments": [
    { "attachmentId": 5001, "fileUrl": "/Uploads/Contracts/5001.pdf", "name": "Sale and Purchase Agreement.pdf" },
    { "attachmentId": 5002, "fileUrl": "/Uploads/Contracts/5002.pdf", "name": "Addendum 1.pdf" }
  ]
}
```

| Field | Type | Required | Rule |
|---|---|---|---|
| `customerId`, `leadId` | int (number or numeric string) | **yes** | **must echo the request**, else the whole answer is refused (`InvalidResponse`). Ownership guarantee at the wire |
| `success` | bool | optional | `false` ⇒ InvalidResponse |
| `selectionRequired` | bool | optional (default false) | CRM says more than one matches ⇒ customer must choose |
| `count` | int | optional | ignored |
| `attachments[]` | array | optional | empty/missing = nothing on record |
| `attachments[].attachmentId` | number or string | **yes for attachment types** | stored as `CrmRecordId`; must be numeric (`long`) to be downloadable |
| `attachments[].name` | string? | recommended | label shown to customer; default labels used if blank |
| `attachments[].fileUrl` | string? | **required for `Layout`** (skipped otherwise) | storage reference; never returned to callers, never logged. Layout records get synthetic ids `LAYOUT-{leadId}`, `LAYOUT-{leadId}-2`… |

Status: 200 ⇒ parse; **404 ⇒ empty list** ("no documents", not an error); 400 ⇒ `RequestRejected`; 401 ⇒ `AuthenticationFailed`; 403 ⇒ `AccessDenied`; 3xx ⇒ `ReferenceRejected`; 5xx/timeout/DNS ⇒ `Unavailable`; non-JSON ⇒ `InvalidResponse`. Genesys sees HTTP 404 `DOCUMENT_NOT_FOUND`, 502 `CRM_REQUEST_REJECTED/CRM_AUTHENTICATION_FAILED/CRM_ACCESS_DENIED/CRM_INVALID_RESPONSE`, or 503 `DOCUMENT_SOURCE_UNAVAILABLE`.

---

## A5. GetCustomerDocumentFile

| Item | Value |
|---|---|
| Business purpose | Download one attachment's bytes through CRM (private storage; TigerCS never sees storage URLs or credentials). |
| Endpoint | `POST /TicketingSystem/GetCustomerDocumentFile` |
| Auth | `X-SECRET-KEY` |
| Timeout | 30 s (headers read first, body streamed under a size cap) |
| Consumer | `CrmDocumentHttpGateway.DownloadAsync` (`:104-141`), `ReadFileAsync` (`:181-217`), `VerifyChecksum` (`:220-235`) |
| CRM insertion code | `docs/Genesys/crm-insertion/TicketingSystemController.GetCustomerDocumentFile.cs` **[Requires Confirmation]** deployed |

### Request

```json
{ "CustomerID": 9001, "LeadID": 12345, "DocumentType": "TigerContract", "AttachmentId": 5001 }
```

(`AttachmentId` is sent as a JSON **number**.)

### Response

* `200` raw bytes. `Content-Type: application/pdf` (declared type is corroborated, not trusted), `Content-Disposition` with safe file name, optional **`X-Content-SHA256`** (hex; if present the bytes must hash to it). **Must not be `text/html`.** ≤ `Crm:MaxDocumentBytes` (10 MB).
* TigerCS verifies from bytes: complete PDF (`%PDF-` header and `%%EOF` trailer) for the three attachment types; allowed types are PDF, PNG, JPEG, GIF, WebP, TIFF (DOC/DOCX/BMP only when declared type/name agree).
* `404` = no such attachment **or** not this customer/lead/type (deliberately indistinguishable) ⇒ `DOCUMENT_NOT_FOUND`.
* 400/401/403/5xx handled as in A4; any redirect is refused.
* CRM must re-check that the attachment belongs to that customer, lead and type before streaming.

## A5b. Unit layout file (`fileUrl`)

Only for `UnitLayout`: `GET {fileUrl}` where `fileUrl` is resolved against `Crm:BaseUrl` (relative, `/x`, or `~/x` supported) or is an absolute https URL on the CRM origin or a host in `Crm:DocumentFileHosts`. The secret is sent **only** to the CRM origin; allow-listed hosts (default `s3.amazonaws.com`) are fetched anonymously. No redirects followed; HTML body rejected; query/user-info never logged (`CrmDocumentHttpGateway.cs:144-175,314-368`). **The new CRM must keep storing unit plans in a form reachable this way, or supply a download action like A5 for layouts.**

---

## A6. Direct database dependency (not an API)

`SELECT` over `tblPayment` joined to `tblLead` (`Type IN (2,3)`, `Status != 6`) from the connection string `ConnectionStrings:CrmDatabase`, used by `PactSqlReceivablesSource.ReadDownPaymentsAsync` (`src/TigerCS.Infrastructure/Modules/Collections/PactSqlReceivablesSource.cs:178-217`) only when `CollectionsSource:PactReceivables:ApplyLegacyExclusions=true`. **[Requires Confirmation]** whether enabled in Production; if so, the new CRM must either expose an equivalent API (a TigerCS change) or a read-compatible view.

---

# Part B – APIs exposed by TigerCS that depend on CRM (must remain stable)

These are **not** CRM APIs. They are listed because their behaviour is a function of the CRM contracts above. Common problem format: `application/problem+json` with `code`, `outcome`; `type` = `https://tigercs.internal/problems/{kebab-code}`. Auth: JWT bearer; Genesys uses a service identity restricted to policy `CustomerVerification`.

| Endpoint | Request | Response / key codes | CRM dependency |
|---|---|---|---|
| `GET /api/genesys/customers/lookup?phoneNumber=` | query | 200 `GenesysCustomerLookupResultDto {phoneNumber, found, crmStatus (Found/NotFound/AmbiguousMatch/Failed/NotSearched), crmBuyers[], externalSources[], tickets[≤10], openTicketCount, screenPop}`; 400 blank phone; 503 `genesys-integration-disabled`. CRM failure ⇒ 200 `crmStatus:"Failed"` | A1 |
| `POST /api/genesys/customers/unit-details` | `{customerReference "crm:{id}" or id, phoneNumber, unitId?, verificationSessionId?}` | 200 `{mode: UnitSelectionRequired|UnitDetails, customerReference, eligibleUnits[], unit, project, handoverDateSource, detailsStatus (Available/NotAvailable/Unavailable), sale, financialDetailsStatus (VerificationRequired/VerificationFailed/Unavailable/NotAvailable/Available)}`; 400; 403 `CUSTOMER_NOT_VERIFIED`/`UNIT_NOT_ELIGIBLE`; 409 `CUSTOMER_AMBIGUOUS`; 502 `CRM_UNAVAILABLE`; 503 | A1, A2 |
| `POST /api/genesys/verification/buyer-lookup` | `{phoneNumber}` | 200 `Found` + masked destination + units; 404 `CUSTOMER_NOT_FOUND`; 409 `CUSTOMER_AMBIGUOUS`; 502 `CRM_AUTHENTICATION_FAILED`/`CRM_INVALID_RESPONSE`; 503 `CRM_UNAVAILABLE`/`DOCUMENT_COPY_DISABLED` | A1 |
| `POST /api/genesys/verification/otp/send` | `{phoneNumber, crmUnitId?, channel?, language?}` | 200 `CodeSent/AlreadySent/UnitSelectionRequired` (+`challengeId`, `maskedDestination`, `units[{crmUnitId, leadId, unitNumber, projectName}]`); 403 `UNIT_NOT_OWNED`; 422 `NO_EMAIL_ON_RECORD`/`NO_MOBILE_ON_RECORD`; 429 + `Retry-After`; 502/503/504 | A1 |
| `POST /api/genesys/verification/otp/resend` | `{challengeId}` | 404/410/423/429/502/503/504 | A1 |
| `POST /api/genesys/verification/otp/verify` | `{challengeId, code}` | 200 `Verified` + `session`; 400 `OTP_INVALID`; 404; 409; 410; 423 | none |
| `POST /api/genesys/documents/send-copy` | header `Idempotency-Key` (1–128 chars `[A-Za-z0-9._:-]`); body `{verificationSessionId, documentType (Contract/ReservationForm/UnitLayout/RegistrationReceipt), crmUnitId?, recordId?, deliveryChannel?, crmLeadId?, conversationId?, serviceRequestId?}` | 200 `Sent/SelectionRequired{choices[{recordId,label,unitNumber,issuedOn}]}`; 202 `Queued/DeliveryUnconfirmed`; 400; 403 `VerificationFailed/OwnershipMismatch/NotPermitted/CRM_CUSTOMER_NOT_RESOLVED`; 404 `DOCUMENT_NOT_FOUND`; 409 `IDEMPOTENCY_KEY_REUSED`; 422; 501; 502; 503 | A1, A4, A5/A5b |
| `GET /api/customers/{customerKey}/documents[?crmLeadId=]`, `…/{crmLeadId}/{documentType}/{recordId}/file`, `POST …/send` | `customerKey = crm:{customerId}` | `CustomerDocumentsDto {status Ready/UnitSelectionRequired/NoUnits/NotCrmCustomer/CustomerNotResolved, units[], groups[], send}`; file stream with `Cache-Control: private, no-store` | A1, A4, A5 |
| `GET /api/crm/buyers?phoneNumber=` | query | 200 array (≤1) of `{customer, units[]}`; 404 `buyer-not-found`; 401 `crm-unauthorized`; 400 `crm-invalid-response`; 409 `crm-buyer-ambiguous-customer-match`; 502 `crm-unavailable` | A1 |
| `GET /api/crm/units/{id}`, `/units/search`, `/units/{id}/contacts` | | **always 502 `crm-unavailable`** under `Crm:Provider=Http` | none (unimplemented) |
| `GET /api/customers/search?phoneNumber=` | | `CustomerSearchResultDto` with `crmStatus` and `crmFailureKind` | A1 |
| `POST /api/tickets` (CRM part) | `crmBuyerCustomerId, crmBuyerLeadId, crmBuyerUnitId, crmBuyerProjectId` (all or none), `crmBuyerCustomerName, crmBuyerProjectName, crmBuyerUnitNumber` | no CRM call at creation | none |
| `GET /api/collections/customers/lookup?phone=`, `/customers/crm/{crmCustomerId}/units`, `GET /api/collections/crm-owners/status` | | `CustomerUnitLinkResultDto {crmStatus,…}`; `CrmOwnerState` | A1 / local A3 copy |

Sample (*constructed* from `CrmDocumentCopyResult`, `CrmDocumentCopyDtos.cs:141`; exact serialised casing and the `code` value on success **[Requires Confirmation]**) send-copy call:

```http
POST /api/genesys/documents/send-copy
Idempotency-Key: 6f1c0e2a-example-key-01
Content-Type: application/json

{ "verificationSessionId": "00000000-0000-0000-0000-000000000001", "documentType": "Contract", "recordId": "5001" }
```

```json
{ "status": "Sent", "documentType": "Contract", "recordId": "5001",
  "deliveryChannel": "Email", "maskedDestination": "c***@e***.com", "deliveryRequestId": 101, "duplicate": false }
```

---

# Part C – CRM operations that exist only as proposals

`GetUnit?crmUnitId=`, `SearchUnits?unitNumber=&propertyName=`, `GetUnitContacts?crmUnitId=` (`docs/Genesys/CRM-Required-Contracts.md` §4, `docs/Genesys/crm-contracts/get-unit*.json`, `search-units*.json`) and a phone search for `ICrmCustomerLookupGateway`. **No TigerCS HTTP client exists for them**; `UnimplementedCrmHttpGateway` throws. Route names were explicitly "proposals". They are **not** needed to keep today's behaviour unchanged.

---

# Part D – Error and envelope summary the new CRM must honour

| Case | Required behaviour | Why |
|---|---|---|
| Wrong/missing `X-SECRET-KEY` | HTTP 401, JSON body — **never 302/login HTML, never 200 HTML** | HTML/redirect is treated as an invalid response; 401 ⇒ "fix configuration" alert |
| Valid secret, forbidden | 403 JSON (documents) | `CRM_ACCESS_DENIED` |
| Not found (buyer) | `200 {success:true, found:false}` **or** 404 | both handled |
| Not found (unit details) | 200 `found:false` **or** 404 | both ⇒ NotAvailable |
| Not found (documents list) | 404 or empty `attachments` | empty list |
| Not found / not owned (file) | 404 | indistinguishable by design |
| Bad request | 400 JSON `{success:false, message}` | logged as TigerCS defect, not retried |
| Failure | 5xx/timeout | "unavailable", retryable |
| Envelope | camelCase JSON, `success` bool always present on ticketing-system routes | `success:false` is an error |
