# Dashboard closed-count investigation (static code analysis, no DB access)

Observed: Total Closed 3,217 = Reviewed 28 + Not Reviewed 3,189; Human 1,740 + AI 1,319 = 3,059; Status "Closed" 3,113.

## Why Human + AI is 158 below Total Closed
- Total = Reviewed + Not Reviewed: every Closed ticket in scope whose latest `Closed` status-history time is in the period (`TicketQueryFilters.LatestClosureBetween`, `InClosureCategory`).
- Human / AI use the same scope and dates but also require the latest closing audit action to be `Close` (or `AutoCloseQueueingSystem` with a named employee) for Human, or `AutoCloseByAi` for AI (`TicketQueryFilters.LatestClosureIs`, `TicketClosureCategory`).
- Other closures fall in neither bucket: `AutoCloseCustomerInactivity`, `AutoCloseDocumentDelivery`, `AutoCloseAiOnlyTimeout`, `AutoCloseQueueingSystem` with `ClosedByEmployeeId=(none)`, or no closing audit row (legacy / status-history-only).
- The UI has no "System / Other" row. The split of the 158 needs a query on `AuditEntries`.

## Why Status shows 3,113 instead of 3,217
- Status card = tickets *created* in the period grouped by current status; "Closed" = created in period AND currently Closed (drill-down uses createdFrom/createdTo).
- Total Closed = tickets *closed* in the period, regardless of creation date. Status also honours the status filter and `CurrentOwnerEmployeeId`; closure ignores the status filter.

## Conclusion
Different date fields, filters and classification rules, by design - not a calculation bug. No category or logic was added or changed. Options needing approval: a "System / other" row with drill-down; clearer Status card label.
