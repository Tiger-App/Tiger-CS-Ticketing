# Customer Details · Messages History tab

The messages Tiger CRM has sent a customer (CRM keeps them in `tblBroadcastRecipients` joined to `tblBroadcast`), newest first, with
filters, server-side paging and the content of an email on demand. **Nothing is stored in TigerCS** — no table, no snapshot, no
background job. Every view asks CRM live through the existing authenticated CRM integration (`Crm:BaseUrl` + `X-SECRET-KEY`).

## CRM contract (assumed — CRM-side code was not available to this change; confirm against the real endpoints)

`POST {Crm}/TicketingSystem/GetCustomerMessages`

```json
{ "CustomerID": 9001, "MessageType": "Email", "Status": "Failed", "DateFrom": "2026-10-01", "DateTo": "2026-10-31",
  "Page": 1, "PageSize": 25, "SortOrder": "Desc" }
```
`MessageType`, `Status`, `DateFrom`, `DateTo` are `null` when not filtering; dates are `yyyy-MM-dd`, both **inclusive**. CRM must filter, sort (newest
first) and page — TigerCS never loads a whole history.

```json
{ "customerId": 9001, "totalCount": 30, "page": 1, "pageSize": 25,
  "messageTypes": ["Email", "SMS", "WhatsApp"], "statuses": ["Sent", "Failed"],
  "messages": [ { "messageId": 7001, "sentDate": "2026-11-02T08:00:00", "type": "Email", "toAddress": "a@b.c", "subject": "…",
                  "message": "…", "status": "Sent", "errorMessage": null, "hasContent": true } ] }
```
`messageTypes` / `statuses` are optional (the filters then offer what the page shows). `type` and `status` are opaque text, so **every type CRM returns**
is shown. `404` = nothing on record (an empty history).

`POST {Crm}/TicketingSystem/GetCustomerMessageContent` with `{ "CustomerID", "MessageID" }`
→ `{ "customerId", "messageId", "type", "subject", "contentType": "html" | "text", "content" }`. CRM must re-check that the message belongs to that
customer and answer `404` otherwise.

TigerCS refuses (502 `CRM_INVALID_RESPONSE`) any 200 whose `customerId` (and `messageId`, for content) is not the one asked about.

## Routes (TigerCS.Api, `AuthenticatedStaff` + `Customers.View`)

| Route | Purpose |
|---|---|
| `GET /api/customers/{customerKey}/messages?type&status&from&to&page&pageSize` | One page, newest first. `pageSize` default 25, max 100. |
| `GET /api/customers/{customerKey}/messages/{messageId}/content` | One message's content (numeric id from the list). |

Web (`/Customers/{key}`): `?handler=MessagesPanel` (lazy tab fragment), `?handler=MessageContent&message={id}` (sandboxed content page), `?tab=messages`
(no-JavaScript path; also what Retry and the pager links use). Filter fields: `mtype`, `mstatus`, `mfrom`, `mto`, `mpage`.

## Access (every call)

1. The customer must be **visible to the signed-in agent** — the same department-scoped check as the Customer Profile (`CustomerDirectoryAppService.GetProfileAsync`). Not visible = not found (CRM is not asked).
2. Messages exist only for a **CRM customer** (`crm:{id}`); the CRM customer id comes from that visible profile, never from the browser. A CRM customer with no tickets is covered the same way. Any other customer gets "available only for customers identified in CRM".
3. The content route asks CRM for that customer's message only; the gateway refuses an answer for any other message.

## Loading and states

* The tab is a placeholder when the page loads — **CRM is not called until the tab is opened** (or `?tab=messages`).
* **Loaded, empty** ("CRM has not sent this customer any messages" / "No messages match these filters") is a different state from **CRM unavailable / rejected** (an alert with Retry and no table, "This is not an empty history"). Codes: 503 `MESSAGE_SOURCE_UNAVAILABLE` (CRM unreachable/5xx); 502 `CRM_AUTHENTICATION_FAILED` (401), `CRM_ACCESS_DENIED` (403), `CRM_REQUEST_REJECTED` (400), `CRM_INVALID_RESPONSE`.
* The message column is a plain-text preview (markup, scripts and styles removed, 160 characters). Dates are shown as CRM reports them (no time-zone conversion).

## Opening an email body

CRM content is untrusted markup. It is served as its **own document** with `Content-Security-Policy: sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:; …`
(no scripts, forms, remote images or framing; the sandbox gives it an opaque origin so the Ticketing session is out of reach), `nosniff`, `no-store`, `no-referrer`.
The app-wide CSP middleware leaves that one response's policy alone (`CustomerMessageContentPage.CspOverrideKey`). Plain-text content is HTML-encoded into a `<pre>`.

## Not verified here

CRM was not reachable from the build environment, so the two CRM routes above have only been exercised against an in-process stub that follows this contract.
