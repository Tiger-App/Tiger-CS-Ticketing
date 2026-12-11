# Dashboard closed-count investigation

**Evidence status.** No database was reachable from the development environment, so the *actual* closure reasons behind the 158 tickets are **not yet known** and are not assumed here. The code analysis below shows which categories *can* produce a "neither Human nor AI" closure. Run the read-only script `Diagnose_TigerCS_PROD_ClosedBy_HumanAiSystem_ReadOnly.sql` (repo root) against production to get the real breakdown by `AuditEntries.Action`, then paste result sets 1 and 2 into the PR.

Observed on the dashboard: Total Closed 3,217 = Reviewed 28 + Not Reviewed 3,189; Human 1,740 + AI 1,319 = 3,059 (158 short); Status "Closed" 3,113.

## 1. Why Human + AI was 158 below Total Closed (cause, from code)
- Total Closed = Reviewed + Not Reviewed = every `Closed` ticket in scope whose **latest** `Closed` status-history time is in the period (`TicketQueryFilters.LatestClosureBetween`, `InClosureCategory`).
- Human / AI used the same scope and dates but also required the ticket's **latest closing `AuditEntries` row** to be `Close` (or `AutoCloseQueueingSystem` naming an employee) for Human, or `AutoCloseByAi` for AI (`LatestClosureIs`).
- Closures that can match neither (by code; `TicketClosureCategory.cs`): `AutoCloseCustomerInactivity`, `AutoCloseDocumentDelivery`, `AutoCloseAiOnlyTimeout`, `AutoCloseQueueingSystem` with `ClosedByEmployeeId=(none)`, and Closed tickets with **no** closing audit row (legacy / backfilled / status-history-only).
- Which of these make up the 158 must be read from the data (script result set 2).

## 2. Change made: "System / Other" (approved)
`TicketClosureCategory.ClosedBySystem` = Closed **and not** Human **and not** AI - the exact complement of the two existing predicates (`TicketQueryFilters.InClosureCategory`). No existing predicate was changed.
- Invariant: Human + AI + System / Other = Reviewed + Not Reviewed = Total Closed, for every scope and filter (same scope, same closure-date range, same status-filter exemption as the other closure cards). Regression-tested.
- New `DashboardKpisDto.ClosedBySystemTickets` (appended, default 0) and `DashboardClosureCounts.ClosedBySystem`; same query scope as the other closure counts, so employee / department-head / manager visibility, owner and department filters and the date range apply identically.
- Drill-down: `/Tickets?view=closed&ticketStatus=Closed&closureCategory=ClosedBySystem&closedFrom&closedTo` (parsed by the existing `closureCategory` filter, so list = card).
- Percentages (display only) are each category's share of Total Closed.
- The Management Dashboard company page still shows Human / AI only and is unchanged.

## 3. Why Status shows 3,113 instead of 3,217 (from code; unchanged)
- The Status card is **creation-date** volume: tickets *created* in the period grouped by *current* status ("Closed" = created in period AND currently Closed); drill-down uses `createdFrom/createdTo`; it honours the status filter and `CurrentOwnerEmployeeId`.
- Total Closed is **closure-date**: tickets *closed* in the period regardless of creation date; ignores the status filter.
- Different date field and filters by design; no calculation was changed. The card is now titled **"Created Tickets by Current Status"** with a "By creation date" tag, the Closed section is tagged "By closure date", and the page subtitle says so. Script result set 4 splits the gap into closed-in-period tickets created earlier vs created in the period.

## 4. Verification
New tests: `DashboardClosedBySystemTests` (every closure reason lands in exactly one bucket; reopen judged by latest closure; date range and status-filter behaviour; department head / department filter / employee / manager scopes; drill-down rows equal the counted tickets) and `ShellRenderTests` (Closed By counts, percentages and links; Status rename and date-basis labels). The full existing suite passes.

## 5. Final verification (before merge)
- **Screenshots** (`before-/after-desktop-1440-light|dark.png`, rendered at 1440px; "before" uses the base commit's own stylesheet). The application has **no dark theme** (no `prefers-color-scheme` rules or toggle in `site.css`), so the dark captures are byte-identical to the light ones; no dark mode was added.
- **Drill-downs**: `DashboardDrillDownEndToEndTests` follows every KPI card, Reviewed, Not Reviewed, Average Score, Human, AI and System / Other link from the rendered dashboard into the real Tickets page and asserts the Api request it sends (category, Closed status, closure date range, department filter; My Tickets = the viewer; current-state cards carry no closure dates; the Reviewed modal and the score open the same modal for the same period). This found and fixed a raw `ClosedBySystem` label on the Tickets page (`TicketDisplay.ClosureCategoryLabel`).
- **Diagnostic script**: parses as T-SQL (21 statements; only temp tables are written); its Bucket / Reason expressions are executed by `ClosedBySystemDiagnosticScriptTests` over nine seeded closure scenarios and agree with the dashboard. Not executed on SQL Server (none available) and **not run against production data**: the real breakdown of the 158 is still to be produced by running it. Result set 3b lists every closed ticket with no closing audit row; result set 5 reports whether the AuditEntries index exists.
- **SQL Server translation**: `ClosedBySystemQueryShapeTests` generates the T-SQL the provider would send: two negated copies of the Human / AI predicates, set-based, no join, AuditEntries referenced exactly as often as Human + AI together.
- **Performance note**: `AuditEntries` has no (EntityType, EntityId) index unless `Optional_TigerCS_PROD_AuditEntries_EntityIndex.sql` was applied. Human and AI already look up each closed ticket's audit rows; System / Other adds the same again (one extra COUNT per dashboard load). Check result set 5 before release.
