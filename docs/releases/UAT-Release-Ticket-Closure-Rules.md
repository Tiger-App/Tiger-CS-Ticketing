# UAT release — ticket closure rules

[Pull request 362](https://github.com/Tiger-App/Tiger-CS-Ticketing/pull/362). This document is current for ticket closure; where an older document
says TigerCS closes tickets on a timer or after document delivery, this one applies.

## Closure rules

| Who closes | When |
|---|---|
| Employee | Manual Resolve and Close (unchanged). |
| Genesys AI | Only on `closedByAi: true`, and only when no person has been involved in the ticket. |
| Queueing System | Its `TicketClosed` / `TicketCancelled` events (processing unchanged; `PerformedByUserId` not required). |
| TigerCS itself | **Never.** No inactivity, time-limit or document-delivery closure. |

* Silent website/chat conversations that a person answered are flagged for human follow-up (job `chatbot-human-follow-up`, every minute). Nothing is closed.
* A failed or unconfirmed document delivery is recorded on the ticket (`DocumentDeliveryFailed`); the ticket stays open.
* A Queueing closure is counted under the employee who was holding the ticket (audit value `ServedByEmployeeId`). The audit entry, status history and
  timeline keep the user who actually performed the closure. With no holder, the named closer applies, otherwise it is a system closure.

## Known limits

* "Closed By" credit applies to closures made after deployment. **Tickets Worked** is calculated from assignment history, so it also changes for past dates.
* More tickets stay open until the AI or an employee closes them; open counts and SLA breaches may rise.
* The AI guard depends on Genesys reporting the person's involvement. Not verified against live Genesys.

## Package

Built from the merge commit with `tools/build-release.sh` (tests, EF model-drift check, publish of Api and Web, idempotent SQL, manifest with sha256).
The same build is available as the manual **Release package** GitHub workflow. Check the zip against `MANIFEST.txt` before deploying.

## Deploy to UAT

1. **Database:** this release adds **no migration**. The UAT database must already contain every migration on `main`; compare
   `__EFMigrationsHistory` with the included `TigerCS-all-migrations.idempotent.sql` and apply that script only if something is missing (back up first).
2. Back up the current UAT Api and Web folders, including their environment configuration.
3. Stop **every** instance of the old TigerCS Api before starting the new one. An old instance left running can still close tickets.
4. Copy `api/` and `web/` from the package over the UAT sites. Keep the UAT environment variables; do not copy committed `appsettings*.json` values over them.
5. Set `BackgroundJobs__Enabled=true` and start the Api. At start-up it deletes the old recurring jobs `chatbot-inactivity-close` and `ai-only-auto-close`
   and registers `chatbot-human-follow-up`. With the setting `false`, the old registrations stay in Hangfire storage.
   Enabling background jobs also starts the SLA sweep and e-mail dispatch (including any backlog).
6. `AiOnlyAutoClose__*` settings are no longer read and can be removed.

`tools/deploy/Deploy-TigerCS.ps1` has fixed site names and paths for the server named in its header. **Do not run it against Production for this release.**

## UAT checks

| # | Check | Expected |
|---|---|---|
| 1 | Health endpoints of Api and Web | 200 |
| 2 | Hangfire recurring jobs | the two old jobs absent; `chatbot-human-follow-up` present |
| 3 | Website chat left silent past the old timeout | stays open |
| 4 | Same, after a human agent replied | stays open, flagged for follow-up |
| 5 | Document request sent, and one that fails | ticket stays open; failure recorded on the ticket |
| 6 | `closedByAi: true` with no person involved | closed by AI |
| 7 | `closedByAi: true` after a person handled the ticket | stays open |
| 8 | Employee Resolve and Close | works as before |
| 9 | Queueing close with no `PerformedByUserId` | closed; counted under the holding employee on Dashboard, Management Dashboard and history |
| 10 | Queueing close performed by a supervisor | counted under the holding employee; history names the supervisor |
| 11 | Management Dashboard Excel export | same closer as on screen |

## Rollback

Redeploy the previous build (restore the folders from step 2). No database change needs reverting. The previous build registers its old closure jobs
again and **will resume automatic closure**, including for tickets that stayed open under this release; set `BackgroundJobs__Enabled=false` or the
inactivity timeouts to `0` first if that is not wanted.
