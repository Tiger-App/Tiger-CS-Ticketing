# Customer Details · Messages History tab

The messages Tiger CRM has sent a customer (CRM keeps them in `tblBroadcastRecipients` joined to `tblBroadcast`), paged, read live through the existing
authenticated CRM integration (`Crm:BaseUrl` + `X-SECRET-KEY`). **Nothing is stored in TigerCS** — no table, no snapshot, no background job.

## CRM contract — verified against the real CRM

Checked by hand with Postman: HTTP 200, ~180 ms, `TotalCount` **4025** for CRM customer **296050**.

```
GET {Crm}/TicketingSystem/GetCustomerMessages?customerID=296050&page=1&pageSize=5
X-SECRET-KEY: <existing Crm:SecretKey>          (no request body)
```
```json
{ "StatusCode": 200, "StatusMessage": "Success", "TotalCount": 4025, "Page": 1, "PageSize": 5,
  "Data": [ { "ID": 1304991559, "ToAddress": "customer@example.com", "Type": "Email", "Subject": "Example subject",
              "Message": "Open it to see the email content", "Status": "Sent", "SentDate": "2026-10-10 12:09:50", "ErrorMessage": "" } ] }
```

| CRM field | TigerCS |
|---|---|
| `Data` | `Messages` / `items` |
| `ID` | `MessageId` (text) |
| `SentDate` | parsed **exactly** as `yyyy-MM-dd HH:mm:ss`, kept as CRM's clock (no time-zone conversion); another shape is a contract error |
| `Type`, `ToAddress`, `Subject`, `Message`, `Status`, `ErrorMessage` | same names; CRM's empty text (`""`) is "none" |
| `TotalCount`, `Page`, `PageSize` | paging (pages = ⌈TotalCount ÷ PageSize⌉) |

A body is accepted only if `StatusCode` is 200, `TotalCount` is a non-negative number and `Data` is an array.

### What the contract does **not** give (limitations, deliberately not papered over)

* **No `CustomerId` in the response.** TigerCS cannot cross-check that CRM answered for the customer asked about (the earlier design refused an answer naming another customer). Ownership therefore rests on (1) TigerCS's visibility check and (2) the id sent being taken from that visible profile — never from the browser — plus CRM filtering by the id it was sent.
* **No `HasContent`.** There is no way to know which messages have content, so no per-row content action is shown.
* **No type / status / date filter.** CRM has not been shown to support them, so the tab has **no filters** (page-only filtering of a 4,000-message history would be misleading). Rows appear in **CRM's order** — TigerCS does not re-sort a single page. (Newest-first is CRM's to guarantee; confirm it against the real data.)
* **`GetCustomerMessageContent` is still unverified.** It is not called, there is no content route in the Api and no View action in the UI. Re-introduce them only against a verified contract.

## Routes (TigerCS.Api, `AuthenticatedStaff` + `Customers.View`)

| Route | Purpose |
|---|---|
| `GET /api/customers/{customerKey}/messages?page&pageSize` | One page in CRM's order. `pageSize` default 25, max 100. |

Web (`/Customers/{key}`): `?handler=MessagesPanel&mpage=` (lazy tab fragment) and `?tab=messages&mpage=` (no-JavaScript path; what Retry and the pager links use).

## Access (every call)

1. The customer must be **visible to the signed-in agent** — the same department-scoped check as the Customer Profile. Not visible = not found; CRM is not asked.
2. Messages exist only for a **CRM customer** (`crm:{id}`); the CRM customer id comes from that visible profile. A CRM customer with no tickets is covered the same way.

## Loading and states

* The tab is a placeholder when the page loads — **CRM is not called until the tab is opened** (or `?tab=messages`). Paging asks CRM for exactly one page.
* **An empty history is shown only after a valid, successful CRM answer** (HTTP 200, `StatusCode` 200, well-formed) **with zero messages.**
* Everything else is an integration error with its own code and a Retry alert — never an empty list: **404 → 502 `CRM_ENDPOINT_NOT_FOUND`** (route missing/not deployed), 401 → 502 `CRM_AUTHENTICATION_FAILED`, 403 → 502 `CRM_ACCESS_DENIED`, 400 → 502 `CRM_REQUEST_REJECTED`, a malformed / non-success body → 502 `CRM_INVALID_RESPONSE`, unreachable / 5xx / timeout → 503 `MESSAGE_SOURCE_UNAVAILABLE`.
* The Message column is a plain-text preview (markup removed, 160 characters). For an email CRM's text is a placeholder ("Open it to see the email content").
* Logging: path, status code, content type and field-level failures only — no message text, no credential, no customer id.

## Verification status

* Verified: the list route, its query parameters, its response shape and the 296050 total (by hand, on the real CRM).
* Automated tests run against an in-process stub that follows that verified shape (including 296050 → 4025). They have not been run against the live CRM.
