# Queueing System integration - production release runbook

Baseline: `main` @ `acdadc3`. Nothing in this document has been executed against production. Production access, the production migration history and the credential-rotation status could **not** be verified by the author (see section 9, "Gates").

## 1. Order of work (stop at the first failed gate)

1. **Gates** (section 9) all answered "yes", in writing.
2. Full backup of `TigerCS_Ticketing_Prod` on `TGAESHJDBP02`; restore-test or confirm the last restore test. Note backup id/time.
3. Read-only: run `Verify_TigerCS_PROD_AllMigrations_ReadOnly.sql`. Record which migrations are missing. Do **not** assume `AddQueueingIntegration` is applied: `ApplyQueueingTigerPropertiesMappings.sql` only *claims* it.
4. Database scripts, in this order, each first with `@DryRun = 1` (read Messages, expect `DRY RUN SUCCESS`), then `@DryRun = 0`:
   1. any earlier missing migration scripts reported in step 3 (`Deploy_TigerCS_PROD_*.sql`, in migration order);
   2. `Deploy_TigerCS_PROD_AddQueueingIntegration.sql` (no-op if already recorded);
   3. `Deploy_TigerCS_PROD_AddQueueingTicketTypeName.sql` (needs `AddEmployeeReviewActivationCodes` recorded).
5. Re-run `Verify_TigerCS_PROD_AllMigrations_ReadOnly.sql`: every migration present.
6. Data setup (mappings, service account), section 5. Run `Verify_QueueingDepartmentReadiness_ReadOnly.sql`.
7. Deploy `TigerCS.Api` (and `TigerCS.Web`) with `QueueingIntegration:Enabled = false`. Smoke test section 7.1.
8. Set the Queueing configuration (section 3) and `QueueingIntegration:Enabled = true`; restart the Api. Smoke test 7.2.
9. Only now deploy/enable the Queueing System sender (section 4). Smoke test 7.3.

Database before application: the new Api build writes/reads `ExternalTicketTypeName`; the old build ignores it.

## 2. Build and publish

```bash
git fetch origin && git checkout acdadc3   # or the merge commit of the PR that carries this runbook
tools/build-release.sh artifacts/release    # clean tree -> tests -> EF drift check -> publish Api+Web -> idempotent SQL -> zip + sha256 manifest
```

Windows/IIS (existing tooling): `tools/deploy/Publish-TigerCS.ps1`, `tools/deploy/Deploy-TigerCS.ps1`, `tools/deploy/Test-IisReadiness.ps1`, `tools/deploy/Rollback-TigerCS.ps1`. Alternative: the manual *Release package* GitHub workflow.
Sender library: `dotnet build queueing-system/QueueingSystem.Sender.slnx -c Release` (referenced by the Queueing System application; it has no database of its own).

Do not copy `appsettings*.json` values from a developer machine: committed files are secret-free and deliberately off.

## 3. TigerCS production configuration (environment variables on the Api app pool / site)

| Key (env var form) | Value |
|---|---|
| `QueueingIntegration__Enabled` | `true` (step 8 only) |
| `QueueingIntegration__ServiceAccountEmployeeId` | GUID of the integration employee (CS Agent, no department assignment) |
| `Authorization__ServiceIdentity__EmployeeIds__<n>` | the same GUID (must be listed, otherwise the integration refuses) |
| `QueueingIntegration__Authentication__ApiKeys__0__KeyId` | label, e.g. `queueing-prod-1` |
| `QueueingIntegration__Authentication__ApiKeys__0__Sha256` | lower-case hex SHA-256 of the key (see below) |
| `QueueingIntegration__Authentication__HeaderName` | `X-Queueing-Api-Key` (default) |
| `QueueingIntegration__ChannelCode` / `DefaultTicketPriority` / `UserLookupMode` | `WALK_IN_KIOSK` / `Normal` / `Mapping` (defaults) |
| `BackgroundJobs__Enabled` | `true` - **required** for the retry sweep and payload retention; see impact below |

Generate the key once, hand the key to the Queueing System through the secret store, keep only the hash in TigerCS:

```bash
KEY=$(openssl rand -base64 36 | tr -d '\n'); printf '%s' "$KEY" | sha256sum | cut -d' ' -f1
```

Defaults that need no setting: `MaxRetryAttempts 12`, `RetryBaseDelaySeconds 30`, `MaxRetryDelaySeconds 3600`, `BlockedAlertAfterMinutes 15`, `PayloadRetentionDays 90`, `MaxClockSkewSeconds 300`. `ManualChangePolicy` is ignored (always Block).

### Impact of `BackgroundJobs__Enabled = true` (all jobs, not only Queueing)

`appsettings.Production.json` ships it `false`. If production already overrides it to `true` (expected; `docs/system/18` lists it as a required override) nothing changes. If it is currently `false` in the App Service, turning it on starts Hangfire and **all** of these (checked in `Program.cs` and `appsettings.Production.json`):

| Job | Production default after enabling |
|---|---|
| SLA sweep | **runs** - SLA breach/notification behaviour starts |
| Chatbot inactivity closure | removed; only human follow-up flagging runs ([closure rules](UAT-Release-Ticket-Closure-Rules.md)) |
| Outbox dispatcher | **runs** - held Outbox rows (customer/internal e-mails) are delivered, including any backlog |
| Queueing event retry (`queueing-event-retry`, 1 min) and payload retention (`queueing-payload-retention`, 02:17 UTC) | run only while `QueueingIntegration:Enabled` |
| AI-only auto close | removed |
| Collections reminders, receivables refresh (`RefreshEnabled` false), CRM owners, Genesys suppression, auto dispatch | **off** in the Production file |
| Genesys voice reconciliation (#307) | its own setting, `DryRun=false` already shipped; independent of this flag |

So the safe statement is: check the live value first (`BackgroundJobs__Enabled` in the App Service). If it is already `true`, no side effects. If it is `false`, enabling it also starts SLA sweep, follow-up flagging and the Outbox backlog; decide that deliberately, or set it in a separate change window.

## 4. Queueing System (sender) configuration - section `TigerCs`

| Key | Value |
|---|---|
| `TigerCs__BaseUrl` | production Api origin, HTTPS only |
| `TigerCs__ApiKey` | the key (secret store; never in a file) |
| `TigerCs__ApiKeyHeaderName` | `X-Queueing-Api-Key` |
| `TigerCs__RequestTimeoutSeconds` / `MaxAttempts` / `BaseDelayMilliseconds` / `MaxDelaySeconds` | `30` / `5` / `1000` / `60` |

Endpoint: `POST {BaseUrl}/api/integrations/queueing/events`. Monitoring: `GET .../api/integrations/queueing/monitoring` (same key). The sender must pass `ticketTypeName` (and `CompanyName`, customer phone) to `QueueingEventFactory.CreatedAsync`; the Queueing application repository is not in this repo, so that wiring and its outbox table are **its own** release item.

## 5. Production data (not migrations)

Per company: one `QueueingCompanyMappings` row (mandatory); optional `QueueingTicketTypeMappings` overrides; `QueueingUserMappings` for each employee who will be assigned (active member of the ticket's department). Tiger Properties (CompanyId 4): `ApplyQueueingTigerPropertiesMappings.sql` (preview by default, then `@Apply = 1`). Create the integration service-account employee and list it under `Authorization:ServiceIdentity`.

## 6. Rollback

* **Switch off first (no data loss):** `QueueingIntegration__Enabled=false`, restart. The endpoint answers 503; the sender keeps events in its outbox and retries. TigerCS tickets already created stay as normal tickets.
* **Application:** redeploy the previous package (`tools/deploy/Rollback-TigerCS.ps1`). The previous build ignores `ExternalTicketTypeName`; the schema is additive, so the old build runs on the new schema.
* **Schema (only if truly required, after the app is stopped):** headers of `Deploy_TigerCS_PROD_AddQueueingTicketTypeName.sql` (drop column + history row) and `Deploy_TigerCS_PROD_AddQueueingIntegration.sql`. Dropping the Queueing tables loses the event inbox and idempotency history; prefer restoring the pre-release backup.
* If `BackgroundJobs__Enabled` was newly turned on and must be undone: set it back to `false`; Outbox rows stay Pending (nothing is lost).

## 7. Smoke tests

7.1 (Queueing disabled): Web login; open a normal ticket; create a normal ticket; a Genesys test conversation lands as before; Collections pages load; `GET /api/integrations/queueing/monitoring` with the key returns 503/disabled-style answer, not 500.
7.2 (enabled, one test company mapped to a test department, test employee mapped): with `curl`/Postman folder "2. One queue ticket's whole life":
1. No key / wrong key -> 401.
2. `TicketCreated` -> 201, one Open unassigned ticket (channel Walk in / Kiosk, source QueueingSystem, service name shown).
3. Resend identical -> 200 `Duplicate`; same EventId with changed body -> 409.
4. `TicketAssigned` -> ticket InProgress, owner = mapped employee; `TicketReassigned` -> new owner, history kept.
5. `TicketReturned` -> Open, no owner; `TicketAssigned` again.
6. `TicketClosed` -> Closed/Resolved, no customer e-mail sent; a stale (lower sequence) event -> `Superseded`; event for an unmapped company -> 202 `COMPANY_NOT_MAPPED`, then add the mapping and confirm the retry job applies it within ~1-2 min.
7. Second ticket: create then `TicketCancelled` -> Closed/Cancelled; a later `TicketAssigned` re-opens it to InProgress (queue-side reopen).
8. In Web, manual assign/close of a queue ticket is refused (409), notes still work.
9. Monitoring: `alertCount = 0`; no `Failed` events.
7.3: one real kiosk ticket end to end from the Queueing System; check the same on TigerCS and compare ids.
Delete nothing; test tickets are closed/cancelled and labelled.

## 8. Verification evidence for this release

See the final report: Release build 0 warnings/0 errors; full suite 10,040 passed / 0 failed / 56 skipped against a real SQL Server 2022 (the 56 are the `TIGERCS_PERF_SQL` performance gate, not enabled in CI either); CI on `main` green with SQL Server; both PROD scripts executed on a disposable SQL Server (dry run, commit, re-run, wrong-database abort, partial-state abort).

## 9. Gates that only a human can close

1. Production migration history checked with `Verify_TigerCS_PROD_AllMigrations_ReadOnly.sql` and attached.
2. Backup taken and restore-tested; rollback owner named.
3. **Credential rotation confirmed.** PR #308 said "do not merge until the exposed credentials have been rotated"; it was merged. The repository cannot show whether the rotation (SMTP mailbox password and anything else in git history, see `docs/releases/PR-292-Secret-Rotation.md`) was done. Written confirmation from the credential owner is required.
4. Live value of `BackgroundJobs__Enabled` known and its impact accepted (section 3).
5. Target environment (server `TGAESHJDBP02`, database `TigerCS_Ticketing_Prod`) confirmed by the person executing.
6. Queueing System team has shipped the sender change and its own outbox migration (their repository).
