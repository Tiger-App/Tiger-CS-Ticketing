/*
================================================================================
 Diagnose_TigerCS_PROD_VoiceFollowUpCollections_ReadOnly.sql      (SELECT ONLY - NO WRITES)
 Database : TigerCS_Ticketing_Prod

 AI-to-Human voice follow-up: the Call Center is the first human follow-up point for an unresolved AI voice conversation, INCLUDING Collections tickets.

 WHAT IT SHOWS
   1. Stuck      - open AI-owned (no human owner) tickets in COLLECTIONS whose phone call ended and that are flagged RequiresHumanFollowUp. These are the tickets the
                   previous Collections exclusion left on the AI Agent. Class BACKLOG = call ended longer than 24 h ago: the recurring job does NOT move these until
                   VoiceCallReconciliation:CollectionsBacklogRecoveryEnabled=true; recover them with the admin dry-run endpoint
                       GET  /api/admin/genesys/voice-follow-up/recovery               (preview, writes nothing)
                       POST /api/admin/genesys/voice-follow-up/recovery {ticketIds, dryRun}
                   Class NEW = inside the look-back: the (fixed) job routes them to the Call Center by itself.
   2. Monitoring - open AI-owned flagged ended voice tickets in ANY department, by department and age (must trend to 0).
   3. Mismatch   - department routing diagnostics: tickets created in the last 30 days whose GenesysInquiryIngested audit recorded a routing mismatch
                   (for example a "Maintenance" call resolved to Collections), plus the GenesysDepartmentRoutingMismatch audit rows.

 THE RECOVERY IS PERFORMED BY THE APPLICATION, NOT BY SQL (Round Robin cursor, assignment history, audit and notification would be bypassed).
 READ-ONLY: SELECTs and session temp tables only; READ UNCOMMITTED. No customer name / phone / e-mail is selected.
================================================================================
*/
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @ExpectedDb sysname = N'TigerCS_Ticketing_Prod';
IF DB_NAME() <> @ExpectedDb
BEGIN
    DECLARE @m nvarchar(400) = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'], this diagnostic is for [' + @ExpectedDb + N'] only.';
    THROW 50702, @m, 1;
END;

DECLARE @Now datetime2 = SYSUTCDATETIME();
DECLARE @ColId int = (SELECT TOP (1) DepartmentId FROM dbo.Departments WHERE Code = N'COL');

SELECT t.TicketId, t.TicketNumber, t.CurrentDepartmentId, d.Code AS CurrentDepartmentCode, t.OriginatingDepartmentId, t.CreatedAtUtc,
       MAX(COALESCE(i.EndReceivedAtUtc, i.EndedAtUtc)) AS CallEndedUtc
INTO #S
FROM dbo.Tickets t
JOIN dbo.Departments d ON d.DepartmentId = t.CurrentDepartmentId
JOIN dbo.TicketInteractions i ON i.TicketId = t.TicketId AND i.Source = 2 AND i.ChannelId = 1 AND i.EndedAtUtc IS NOT NULL
WHERE t.TicketStatus = 1 AND t.CurrentOwnerEmployeeId IS NULL AND t.AiAgentOwnerEmployeeId IS NOT NULL
  AND t.FirstHumanResponseAtUtc IS NULL
  AND EXISTS (SELECT 1 FROM dbo.TicketInteractions f WHERE f.TicketId = t.TicketId AND f.RequiresHumanFollowUp = 1)
  AND NOT EXISTS (SELECT 1 FROM dbo.TicketInteractions l WHERE l.TicketId = t.TicketId AND l.Source = 2 AND l.EndedAtUtc IS NULL AND l.InactivityClosedAtUtc IS NULL)
  AND (t.IntegrationSource IS NULL OR t.IntegrationSource <> N'QueueingSystem')
GROUP BY t.TicketId, t.TicketNumber, t.CurrentDepartmentId, d.Code, t.OriginatingDepartmentId, t.CreatedAtUtc;

PRINT '--- 1. Stuck COLLECTIONS voice tickets (AI-owned, call ended, human follow-up needed)';
SELECT TicketId, TicketNumber, CreatedAtUtc, CallEndedUtc, DATEDIFF(HOUR, CallEndedUtc, @Now) AS HoursSinceCallEnded,
       CASE WHEN CallEndedUtc < DATEADD(HOUR, -24, @Now) THEN 'BACKLOG_(needs_approved_recovery)' ELSE 'NEW_(job_routes_it)' END AS Class
FROM #S WHERE CurrentDepartmentId = @ColId ORDER BY CallEndedUtc;

PRINT '--- 2. Monitoring: all departments, AI-owned flagged ended voice tickets';
SELECT CurrentDepartmentCode, COUNT(*) AS Tickets, MIN(CallEndedUtc) AS OldestCallEndedUtc, MAX(DATEDIFF(HOUR, CallEndedUtc, @Now)) AS OldestHours
FROM #S GROUP BY CurrentDepartmentCode ORDER BY Tickets DESC;

PRINT '--- 3. Department routing mismatch (Genesys ingestion diagnostics, last 30 days)';
SELECT a.EntityId AS TicketId, a.OccurredAtUtc, a.AfterValue
FROM dbo.AuditEntries a
WHERE a.Action = N'GenesysDepartmentRoutingMismatch' AND a.OccurredAtUtc >= DATEADD(DAY, -30, @Now)
ORDER BY a.OccurredAtUtc DESC;

DROP TABLE #S;
