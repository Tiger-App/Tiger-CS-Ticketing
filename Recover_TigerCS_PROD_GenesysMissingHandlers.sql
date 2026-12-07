-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY - HISTORICAL RECOVERY of MISSING Genesys HANDLER ROWS (TicketInteractionHandlers).
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any read or change)
-- ## NOT EXECUTED by Claude. DRY RUN BY DEFAULT. Needs explicit approval, and a fresh full backup, before @DryRun is set to 0.
-- ## Run Diagnose_TigerCS_PROD_GenesysMissingHandlers_ReadOnly.sql first and compare its result set 4 with this script's PLAN.
-- ############################################################################################
-- WHAT IT DOES
--   Inserts ONLY rows into dbo.TicketInteractionHandlers ("this employee handled this conversation") for non-Phone conversations whose recorded Genesys evidence
--   (TicketInteractions.GenesysAgentId, HumanAgent transcript SenderId) resolves - by the SAME rule the application now uses - to exactly one eligible CS Agent:
--     1. the evidence is a GUID equal to AspNetUsers.GenesysUserId, or
--     2. a bare e-mail equal to NormalizedEmail / GenesysEmail of EXACTLY ONE account that is an active employee, not locked out, holds the CS Agent role and is
--        not a service identity. Two or more accounts = ambiguous = skipped. Phone is skipped. Nothing is guessed.
--   The handler row stores the user's canonical Genesys GUID (the e-mail only if the user has no GUID), Source 2 (Routing, agentId evidence) or 5 (Transcript).
--
-- WHAT IT NEVER DOES (proven inside the transaction, and the run aborts and rolls back if any of it moved)
--   It does not write Tickets (owner, status, closure, SLA, First Human Response, dates), assignments / assignment history, workflow or status history, SLA rows,
--   TicketInteractions (including HandledByUserId), transcript lines, or any existing audit row. Checksums over Tickets and TicketInteractions are compared before
--   and after. Historical ownership, status and SLA therefore stay exactly as they were - including on Closed tickets, which are never reopened.
--   Side effect to be aware of: a handler row widens that CS Agent's VISIBILITY of the ticket (the Activity Timeline and the employee reports now list it).
--
-- IDEMPOTENT: an (interaction, user) pair that already has a handler row is never inserted again (NOT EXISTS here AND the unique index
--   UX_TicketInteractionHandlers_InteractionId_UserId). Re-running finds nothing to do.
-- AUDIT: one NEW audit row per inserted handler (action GenesysMissingHandlerRecovered, entity TicketInteractionHandler, CorrelationId = run id).
--
-- HOW TO RUN (SSMS, connected to TGAESHJDBP02 / TigerCS_Ticketing_Prod). Run as ONE batch (no GO).
--   1. DRY RUN (@DryRun = 1, default): writes NOTHING. Review the PLAN, the skipped counts and the ROLLBACK STATEMENT.
--   2. PILOT: set @TicketId to one ticket from the plan, run dry, then @DryRun = 0. Check the Ticket's Activity Timeline.
--   3. REST: @TicketId = NULL, @DryRun = 0; each run inserts at most @MaxRows (oldest ticket first). Repeat until "Nothing to recover.".
-- ROLLBACK (undo one committed run): set @RollbackRunId to that run's id (printed, and the CorrelationId of its audit rows). @DryRun = 1 lists what would be
--   removed; @DryRun = 0 deletes exactly those handler rows (only if still unchanged) and writes a GenesysMissingHandlerRecoveryRolledBack audit row each.
-- ############################################################################################

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @DryRun bit = 1;                         -- 1 = show the plan, write NOTHING (default).  0 = apply, validate, COMMIT.
DECLARE @TicketId bigint = NULL;                 -- NULL = every candidate; a ticket id = pilot on that ticket only
DECLARE @MaxRows int = 200;                      -- cap per run, oldest ticket first
DECLARE @RollbackRunId uniqueidentifier = NULL;  -- NULL = normal run. A run id = remove the handler rows that run inserted
DECLARE @CsAgentRoleName nvarchar(256) = N'CS Agent';
DECLARE @ServiceIdentity TABLE (EmployeeId uniqueidentifier PRIMARY KEY);   -- Authorization:ServiceIdentity:EmployeeIds (one INSERT per id); leave empty if none
-- INSERT INTO @ServiceIdentity VALUES ('00000000-0000-0000-0000-000000000000');

DECLARE @ExpectedServer sysname = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

-- ---------------------------------------------------------------------------------------------
-- 1. Server + database protection
-- ---------------------------------------------------------------------------------------------
DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: connected to database [' + ISNULL(DB_NAME(), N'?') + N'] on server [' + ISNULL(@ServerName, N'?')
             + N']; this Production script only runs against [' + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50500, @msg, 1;
END;
IF OBJECT_ID(N'dbo.TicketInteractions', N'U') IS NULL OR OBJECT_ID(N'dbo.TicketInteractionMessages', N'U') IS NULL
   OR OBJECT_ID(N'dbo.TicketInteractionHandlers', N'U') IS NULL OR OBJECT_ID(N'dbo.AuditEntries', N'U') IS NULL OR OBJECT_ID(N'dbo.Tickets', N'U') IS NULL
    THROW 50501, 'ABORTED: expected Ticketing tables are missing - wrong database?', 1;
PRINT N'Guard passed: server [' + @ServerName + N'], database [' + DB_NAME() + N'], DryRun=' + CAST(@DryRun AS nvarchar(1))
      + N', TicketId=' + ISNULL(CAST(@TicketId AS nvarchar(20)), N'(all)') + N', RollbackRunId=' + ISNULL(CAST(@RollbackRunId AS nvarchar(40)), N'(none)') + N'.';

-- ---------------------------------------------------------------------------------------------
-- 2. ROLLBACK mode
-- ---------------------------------------------------------------------------------------------
IF @RollbackRunId IS NOT NULL
BEGIN
    DECLARE @Rb TABLE (HandlerId bigint PRIMARY KEY, InteractionId bigint, UserId uniqueidentifier, StillThere bit);
    INSERT INTO @Rb
    SELECT TRY_CAST(a.EntityId AS bigint), TRY_CAST(JSON_VALUE(a.AfterValue, '$.TicketInteractionId') AS bigint), TRY_CAST(JSON_VALUE(a.AfterValue, '$.HandledByUserId') AS uniqueidentifier),
           CASE WHEN EXISTS (SELECT 1 FROM dbo.TicketInteractionHandlers h WHERE h.TicketInteractionHandlerId = TRY_CAST(a.EntityId AS bigint)
                             AND h.TicketInteractionId = TRY_CAST(JSON_VALUE(a.AfterValue, '$.TicketInteractionId') AS bigint)
                             AND h.HandledByUserId = TRY_CAST(JSON_VALUE(a.AfterValue, '$.HandledByUserId') AS uniqueidentifier)) THEN 1 ELSE 0 END
    FROM dbo.AuditEntries a
    WHERE a.CorrelationId = @RollbackRunId AND a.Action = N'GenesysMissingHandlerRecovered' AND TRY_CAST(a.EntityId AS bigint) IS NOT NULL;

    SELECT 'ROLLBACK PLAN' AS ResultSet, @RollbackRunId AS RunId, COUNT(*) AS AuditedInserts, SUM(CAST(StillThere AS int)) AS WillBeRemoved FROM @Rb;
    IF @DryRun = 1 BEGIN PRINT N'Dry run: nothing removed.'; RETURN; END;

    BEGIN TRANSACTION;
    DECLARE @RbRun uniqueidentifier = NEWID();
    DELETE h FROM dbo.TicketInteractionHandlers h JOIN @Rb r ON r.HandlerId = h.TicketInteractionHandlerId AND r.InteractionId = h.TicketInteractionId AND r.UserId = h.HandledByUserId WHERE r.StillThere = 1;
    INSERT dbo.AuditEntries (ActorEmployeeId, Action, EntityType, EntityId, BeforeValue, AfterValue, CorrelationId, OccurredAtUtc)
    SELECT NULL, N'GenesysMissingHandlerRecoveryRolledBack', N'TicketInteractionHandler', CAST(r.HandlerId AS nvarchar(100)), NULL,
           N'{"RolledBackRunId":"' + CAST(@RollbackRunId AS nvarchar(40)) + N'"}', @RbRun, SYSUTCDATETIME()
    FROM @Rb r WHERE r.StillThere = 1;
    COMMIT TRANSACTION;
    PRINT N'Rolled back run ' + CAST(@RollbackRunId AS nvarchar(40)) + N'; rollback audit CorrelationId = ' + CAST(@RbRun AS nvarchar(40)) + N'.';
    RETURN;
END;

-- ---------------------------------------------------------------------------------------------
-- 3. Eligible accounts and evidence (same rule as the application / the read-only diagnostic)
-- ---------------------------------------------------------------------------------------------
DECLARE @EmailAccount TABLE (EmailUpper nvarchar(256) NOT NULL, UserId uniqueidentifier NOT NULL, PRIMARY KEY (EmailUpper, UserId));
INSERT INTO @EmailAccount (EmailUpper, UserId)
SELECT DISTINCT x.EmailUpper, x.UserId
FROM (SELECT UPPER(u.NormalizedEmail) AS EmailUpper, u.Id AS UserId FROM dbo.AspNetUsers u WHERE u.NormalizedEmail IS NOT NULL
      UNION
      SELECT UPPER(u.GenesysEmail), u.Id FROM dbo.AspNetUsers u WHERE u.GenesysEmail IS NOT NULL AND LTRIM(RTRIM(u.GenesysEmail)) <> N'') x;

DECLARE @Eligible TABLE (UserId uniqueidentifier PRIMARY KEY, GenesysUserId nvarchar(64) NULL);
INSERT INTO @Eligible (UserId, GenesysUserId)
SELECT u.Id, u.GenesysUserId
FROM dbo.AspNetUsers u
JOIN dbo.Employees e ON e.EmployeeId = u.Id AND e.DeactivatedAtUtc IS NULL
WHERE (u.LockoutEnd IS NULL OR u.LockoutEnd <= SYSDATETIMEOFFSET())
  AND EXISTS (SELECT 1 FROM dbo.AspNetUserRoles ur JOIN dbo.AspNetRoles r ON r.Id = ur.RoleId WHERE ur.UserId = u.Id AND r.Name = @CsAgentRoleName)
  AND NOT EXISTS (SELECT 1 FROM @ServiceIdentity s WHERE s.EmployeeId = u.Id);

DECLARE @Evidence TABLE (TicketInteractionId bigint NOT NULL, TicketId bigint NOT NULL, RawId nvarchar(64) NOT NULL, HandlerSource tinyint NOT NULL, PRIMARY KEY (TicketInteractionId, RawId));
INSERT INTO @Evidence
SELECT i.TicketInteractionId, i.TicketId, LTRIM(RTRIM(i.GenesysAgentId)), 2
FROM dbo.TicketInteractions i
WHERE i.ChannelId <> 1 AND i.GenesysAgentId IS NOT NULL AND LTRIM(RTRIM(i.GenesysAgentId)) <> N'' AND (@TicketId IS NULL OR i.TicketId = @TicketId);
INSERT INTO @Evidence
SELECT m.TicketInteractionId, i.TicketId, LTRIM(RTRIM(m.SenderId)), 5
FROM dbo.TicketInteractionMessages m JOIN dbo.TicketInteractions i ON i.TicketInteractionId = m.TicketInteractionId
WHERE m.Sender = 2 AND i.ChannelId <> 1 AND m.SenderId IS NOT NULL AND LTRIM(RTRIM(m.SenderId)) <> N'' AND (@TicketId IS NULL OR i.TicketId = @TicketId)
  AND NOT EXISTS (SELECT 1 FROM @Evidence ev WHERE ev.TicketInteractionId = m.TicketInteractionId AND ev.RawId = LTRIM(RTRIM(m.SenderId)))
GROUP BY m.TicketInteractionId, i.TicketId, LTRIM(RTRIM(m.SenderId));

-- resolve: GUID first (final if the GUID belongs to somebody), then the unique-e-mail fallback
DECLARE @Resolved TABLE (TicketInteractionId bigint, TicketId bigint, UserId uniqueidentifier, Canonical nvarchar(64), Source tinyint, RawId nvarchar(64));
INSERT INTO @Resolved
SELECT ev.TicketInteractionId, ev.TicketId,
       COALESCE(g.Id, c.OnlyUserId),
       COALESCE(NULLIF(el.GenesysUserId, N''), ev.RawId),
       ev.HandlerSource, ev.RawId
FROM @Evidence ev
LEFT JOIN dbo.AspNetUsers g ON g.GenesysUserId = ev.RawId
OUTER APPLY (SELECT COUNT(DISTINCT a.UserId) AS N, MIN(a.UserId) AS OnlyUserId FROM @EmailAccount a WHERE a.EmailUpper = UPPER(ev.RawId)) c
JOIN @Eligible el ON el.UserId = CASE WHEN g.Id IS NOT NULL THEN g.Id WHEN c.N = 1 THEN c.OnlyUserId END
WHERE (g.Id IS NOT NULL
       OR (ev.RawId LIKE N'%_@_%._%' AND ev.RawId NOT LIKE N'% %' AND c.N = 1));

-- one row per (interaction, user): Routing evidence (2) wins over Transcript (5); skip pairs that already exist
DECLARE @Plan TABLE (TicketInteractionId bigint, TicketId bigint, UserId uniqueidentifier, Canonical nvarchar(64), Source tinyint, RawId nvarchar(64), PRIMARY KEY (TicketInteractionId, UserId));
INSERT INTO @Plan
SELECT r.TicketInteractionId, MIN(r.TicketId), r.UserId, MIN(r.Canonical), MIN(r.Source), MIN(r.RawId)
FROM @Resolved r
WHERE NOT EXISTS (SELECT 1 FROM dbo.TicketInteractionHandlers h WHERE h.TicketInteractionId = r.TicketInteractionId AND h.HandledByUserId = r.UserId)
GROUP BY r.TicketInteractionId, r.UserId;

DECLARE @Run uniqueidentifier = NEWID();
DECLARE @Take TABLE (TicketInteractionId bigint NOT NULL, TicketId bigint, UserId uniqueidentifier NOT NULL, Canonical nvarchar(64), Source tinyint, RawId nvarchar(64), PRIMARY KEY (TicketInteractionId, UserId));
INSERT INTO @Take
SELECT TOP (@MaxRows) TicketInteractionId, TicketId, UserId, Canonical, Source, RawId FROM @Plan ORDER BY TicketId, TicketInteractionId, UserId;

SELECT 'PLAN: handler rows to insert' AS ResultSet, @Run AS RunId, t.TicketId, t.TicketInteractionId, t.UserId, t.Canonical AS GenesysAgentUserId, t.Source, t.RawId AS EvidenceValue
FROM @Take t ORDER BY t.TicketId, t.TicketInteractionId;
SELECT 'SUMMARY' AS ResultSet, (SELECT COUNT(*) FROM @Evidence) AS EvidenceRows, (SELECT COUNT(*) FROM @Resolved) AS ResolvedEvidence,
       (SELECT COUNT(*) FROM @Plan) AS MissingHandlerPairs, (SELECT COUNT(*) FROM @Take) AS InsertedByThisRun, @MaxRows AS Cap, @DryRun AS DryRun;
SELECT 'ROLLBACK STATEMENT (after a real run)' AS ResultSet,
       N'DECLARE @RollbackRunId uniqueidentifier = ''' + CAST(@Run AS nvarchar(40)) + N''';  -- set @DryRun = 0 in this script to apply' AS Instruction;

IF NOT EXISTS (SELECT 1 FROM @Take) BEGIN PRINT N'Nothing to recover.'; RETURN; END;
IF @DryRun = 1 BEGIN PRINT N'Dry run: nothing was written. RunId (valid only if applied now) = ' + CAST(@Run AS nvarchar(40)); RETURN; END;

-- ---------------------------------------------------------------------------------------------
-- 4. APPLY (handler rows only) + proof that nothing protected moved
-- ---------------------------------------------------------------------------------------------
DECLARE @TicketsBefore bigint = (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Tickets);
DECLARE @InteractionsBefore bigint = (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.TicketInteractions);
DECLARE @MessagesBefore bigint = (SELECT COUNT_BIG(*) FROM dbo.TicketInteractionMessages);
DECLARE @AuditBefore bigint = (SELECT COUNT_BIG(*) FROM dbo.AuditEntries WHERE Action <> N'GenesysMissingHandlerRecovered');

BEGIN TRANSACTION;

DECLARE @Inserted TABLE (HandlerId bigint, TicketInteractionId bigint, UserId uniqueidentifier, TicketId bigint, Source tinyint, Canonical nvarchar(64));
INSERT dbo.TicketInteractionHandlers (TicketInteractionId, TicketId, HandledByUserId, GenesysAgentUserId, Source, ConnectedAtUtc, RecordedAtUtc)
OUTPUT inserted.TicketInteractionHandlerId, inserted.TicketInteractionId, inserted.HandledByUserId, inserted.TicketId, inserted.Source, inserted.GenesysAgentUserId INTO @Inserted
SELECT t.TicketInteractionId, t.TicketId, t.UserId, t.Canonical, t.Source, NULL, SYSUTCDATETIME()
FROM @Take t
WHERE NOT EXISTS (SELECT 1 FROM dbo.TicketInteractionHandlers h WHERE h.TicketInteractionId = t.TicketInteractionId AND h.HandledByUserId = t.UserId);

INSERT dbo.AuditEntries (ActorEmployeeId, Action, EntityType, EntityId, BeforeValue, AfterValue, CorrelationId, OccurredAtUtc)
SELECT NULL, N'GenesysMissingHandlerRecovered', N'TicketInteractionHandler', CAST(i.HandlerId AS nvarchar(100)), NULL,
       N'{"TicketId":' + CAST(i.TicketId AS nvarchar(20)) + N',"TicketInteractionId":' + CAST(i.TicketInteractionId AS nvarchar(20))
       + N',"HandledByUserId":"' + CAST(i.UserId AS nvarchar(40)) + N'","Source":' + CAST(i.Source AS nvarchar(3))
       + N',"GenesysAgentUserId":"' + i.Canonical + N'","TicketChanged":false,"Mechanism":"Recover_TigerCS_PROD_GenesysMissingHandlers"}',
       @Run, SYSUTCDATETIME()
FROM @Inserted i;

IF ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Tickets), 0) <> ISNULL(@TicketsBefore, 0)
   OR ISNULL((SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.TicketInteractions), 0) <> ISNULL(@InteractionsBefore, 0)
   OR (SELECT COUNT_BIG(*) FROM dbo.TicketInteractionMessages) <> @MessagesBefore
   OR (SELECT COUNT_BIG(*) FROM dbo.AuditEntries WHERE Action <> N'GenesysMissingHandlerRecovered') <> @AuditBefore
BEGIN
    ROLLBACK TRANSACTION;
    THROW 50502, 'ABORTED and rolled back: a protected table (Tickets, TicketInteractions, transcript, other audit rows) changed - by this script, or by live traffic during the run (run it in a quiet window and re-run). Nothing was written.', 1;
END;

COMMIT TRANSACTION;
SELECT 'POST: handler rows inserted' AS ResultSet, @Run AS RunId, COUNT(*) AS Inserted FROM @Inserted;
SELECT 'POST: audit rows written' AS ResultSet, AuditEntryId, EntityId AS HandlerId, AfterValue FROM dbo.AuditEntries WHERE CorrelationId = @Run ORDER BY AuditEntryId;
PRINT N'Committed. RunId = ' + CAST(@Run AS nvarchar(40)) + N' (use it as @RollbackRunId to undo). Re-run until "Nothing to recover.".';
