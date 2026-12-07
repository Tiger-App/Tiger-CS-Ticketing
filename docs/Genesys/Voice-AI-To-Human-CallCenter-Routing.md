# AI-to-Human voice routing: the Call Center is first (including Collections)

## Rule
When an AI voice conversation ends **without confirmed resolution** and a person is needed, the ticket goes to the **Call Center** first - **whatever department it was created in, Collections included**, and whether or not the customer, project, unit or tower is identified.

1. `ended` alone is never a handoff request and never closes a ticket. Only an explicit `closedByAi: true` closes, and it is refused once the ticket is flagged for human follow-up.
2. After the no-answer window (`VoiceCallReconciliation:NoAnswerWindowSeconds`, default 300 s from when the end was *received*) the reconciler flags the ticket `RequiresHumanFollowUp`, moves it to the Call Center and deals it to an eligible Call Center CS Agent by the existing Round Robin.
3. If a person already answered (Genesys connect / `routing.agentId`, including one that arrives after `ended`), that person keeps the ticket - Round Robin is not used.
4. If no eligible Call Center agent exists the ticket stays in the Call Center queue (AI Agent remains the recorded owner), is retried every run and writes nothing on a repeat.
5. **Display:** while the ticket waits unowned in the Call Center queue it reads **Pending Human Assignment** (list and details), never "AI (virtual agent)". The AI Agent stays recorded for history, and the ticket is visible and claimable by Call Center agents (Take Ownership) because it is flagged for human follow-up. A live AI conversation is still shown as AI and is not claimable.
6. The change removes the Collections exclusion **only** on this path (`collectionsVoiceFollowUp` in `TicketAutoAssignmentService.RouteExistingTicketToCallCenterAsync`). Normal Collections tower assignment, the Legal exclusion, person-driven transfers and the Collections transfer guard are unchanged.

## What is preserved
Original department (`OriginatingDepartmentId`, the ticket-number prefix), routing/assignment history, AI interaction history, SLA periods and due dates, `FirstHumanResponseAtUtc` (an assignment is not a response), idempotency (second run = no write) and per-ticket concurrency safety.

## Call Center agent responsibilities
Contact and identify the customer; identify project, unit and tower; classify (Unclassified filter on the ticket list, Classify form on the ticket); resolve and close directly when possible; otherwise **transfer** to Collections - the tower collector is then assigned by the normal tower mapping (`CollectionsTicketRoutingService`, `fromCallCenter`) - or to the appropriate department. A ticket is **never** given to a Tower Collector before Call Center handling.
Note: classifying *into* Collections requires a verified tower and unit; a plain transfer does not and falls back to the Collections queue when the tower is unknown.

## Existing stuck tickets (dry-run first)
Collections tickets stuck on the AI Agent from before this change are held back by the recurring job when their call ended more than 24 h ago (class `CollectionsBacklogAwaitingApproval`, logged as a warning), because the job would otherwise move old production data on deploy. Recover them on approval:

```
GET  /api/admin/genesys/voice-follow-up/recovery                      # preview, writes nothing
POST /api/admin/genesys/voice-follow-up/recovery {"ticketIds":[...],"dryRun":true}   # dry run (default)
POST /api/admin/genesys/voice-follow-up/recovery {"ticketIds":[...],"dryRun":false}  # live; 1-200 explicit ids from the preview
```
The response reports what actually happened per ticket (`result`) and in totals: `assigned` (given to a person), `queued` (moved to the Call Center queue, nobody eligible yet), `unchanged` (nothing written: still waiting, or already handled), `skipped` (not eligible), `failed` (error, safe to re-run). `routed` = `assigned` + `queued` and is always 0 on a dry run (`wouldRoute` shows the preview).
Recovery reuses the reconciler: no ticket is created, SLA fields are untouched, anyone who answered / owns / released the ticket is skipped, and a second run changes nothing. Alternatively set `VoiceCallReconciliation:CollectionsBacklogRecoveryEnabled=true` to let the job do it (bounded by `MaxActionsPerRun`).

## Diagnostics and monitoring
`Diagnose_TigerCS_PROD_VoiceFollowUpCollections_ReadOnly.sql` (stuck Collections tickets, per-department monitoring, routing-mismatch audits). Ingestion writes a `GenesysDepartmentRoutingMismatch` audit (diagnostic only, routing unchanged) when the subject/queue names a different department than the one resolved. The timeline no longer labels a conversation end "Human Agent" unless a human handler is recorded.
