/*
================================================================================
 Diagnose_TigerCS_PROD_ClosedBy_HumanAiSystem_ReadOnly.sql      (READ-ONLY - SELECT only)
 Database : TigerCS_Ticketing_Prod

 Why is Human Agent + AI Agent smaller than Total Closed on the Dashboard?  This script classifies every Closed ticket whose LATEST closure
 falls in the period with the SAME rules the application uses (TicketQueryFilters.InClosureCategory / LatestClosureIs / LatestClosureBetween),
 and shows the ACTUAL closure reason (the action of the ticket's latest closing AuditEntries row) of the "System / Other" tickets.
 Nothing is written; temp tables live in tempdb only. Run from a read-only login.

 Set @FromDay / @ToDay (UAE calendar days, inclusive - the Dashboard's date range) and optionally @DepartmentId (CurrentDepartmentId).
 The script sees the WHOLE database (an administrator view). The Dashboard additionally applies the viewer's visibility scope, so a department
 head or employee sees a subset; the bucket definitions are identical.

 Classification (a ticket is counted once, by its latest closing audit row = highest AuditEntryId among the closing actions)
   HUMAN   latest closing action = 'Close', or 'AutoCloseQueueingSystem' whose AfterValue names ClosedByEmployeeId=<id> (not '(none)')
   AI      latest closing action = 'AutoCloseByAi'
   SYSTEM  everything else: AutoCloseCustomerInactivity, AutoCloseDocumentDelivery, AutoCloseAiOnlyTimeout, AutoCloseQueueingSystem with
           ClosedByEmployeeId=(none), or NO closing audit row at all (NO_CLOSING_AUDIT_ROW - legacy / backfilled / status-history-only closure)

 Result sets
   1  Reconciliation: Total closed, Human, AI, System / Other and the difference (must be 0).
   2  System / Other broken down by actual closure reason (action, and for the queueing system whether an employee was named), with share.
   3  Sample of up to 50 System / Other tickets per reason, for inspection.
   3b EVERY closed ticket with no closing audit row at all (not a sample), with how many other audit rows it has and its last audit action.
 4  Cross-check against the Status card: Closed tickets CREATED in the period vs closed IN the period, and the overlap.
 5  Performance guard: AuditEntries row count and whether an (EntityType, EntityId, ...) index exists. The Human / AI / System-Other counts look up each
    closed ticket's audit rows; without that index (Optional_TigerCS_PROD_AuditEntries_EntityIndex.sql) each lookup scans the table.
================================================================================
*/
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @ExpectedDb sysname = N'TigerCS_Ticketing_Prod';
IF DB_NAME() <> @ExpectedDb
BEGIN
    DECLARE @m nvarchar(400) = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'], this script is for [' + @ExpectedDb + N'] only.';
    THROW 50510, @m, 1;
END;

-- ---- Parameters: the Dashboard's date range (UAE days, inclusive) and an optional department ----
DECLARE @FromDay date = '2026-08-13';
DECLARE @ToDay   date = '2026-09-12';
DECLARE @DepartmentId int = NULL;               -- NULL = all departments

-- UAE is UTC+4 with no daylight saving: [start of FromDay, start of the day after ToDay) in UTC, half-open like the Dashboard.
DECLARE @StartUtc datetime2 = DATEADD(HOUR, -4, CAST(@FromDay AS datetime2));
DECLARE @EndUtc   datetime2 = DATEADD(HOUR, -4, CAST(DATEADD(DAY, 1, @ToDay) AS datetime2));

-- Tickets closed in the period: Closed now, and the latest time the ticket entered Closed is in range.
SELECT t.TicketId, t.TicketNumber, t.CurrentDepartmentId, t.CreatedAtUtc,
       MAX(h.OccurredAtUtc) AS LatestClosedAtUtc
INTO   #ClosedInPeriod
FROM   dbo.Tickets t
JOIN   dbo.TicketStatusHistory h
       ON h.TicketId = t.TicketId AND h.Dimension = 1 /* TicketStatus */ AND h.NewValue = 6 /* Closed */
WHERE  t.TicketStatus = 6
  AND  (@DepartmentId IS NULL OR t.CurrentDepartmentId = @DepartmentId)
GROUP BY t.TicketId, t.TicketNumber, t.CurrentDepartmentId, t.CreatedAtUtc
HAVING MAX(h.OccurredAtUtc) >= @StartUtc AND MAX(h.OccurredAtUtc) < @EndUtc;

-- Each ticket's latest closing audit row (highest AuditEntryId among the closing actions).
SELECT c.TicketId, a.AuditEntryId, a.Action, a.AfterValue, a.OccurredAtUtc AS AuditAtUtc
INTO   #LatestClosure
FROM   #ClosedInPeriod c
OUTER APPLY (SELECT TOP (1) ae.AuditEntryId, ae.Action, ae.AfterValue, ae.OccurredAtUtc
             FROM dbo.AuditEntries ae
             WHERE ae.EntityType = N'Ticket' AND ae.EntityId = CAST(c.TicketId AS nvarchar(100))
               AND ae.Action IN (N'Close', N'AutoCloseByAi', N'AutoCloseCustomerInactivity', N'AutoCloseDocumentDelivery',
                                 N'AutoCloseAiOnlyTimeout', N'AutoCloseQueueingSystem')
             ORDER BY ae.AuditEntryId DESC) a;

SELECT c.TicketId, c.TicketNumber, c.CurrentDepartmentId, c.CreatedAtUtc, c.LatestClosedAtUtc,
       l.Action AS LatestClosingAction, l.AfterValue, l.AuditAtUtc,
       CASE
            WHEN l.Action = N'AutoCloseByAi' THEN N'AI'
            WHEN l.Action = N'Close' THEN N'HUMAN'
            WHEN l.Action = N'AutoCloseQueueingSystem' AND l.AfterValue IS NOT NULL
                 AND l.AfterValue LIKE N'%ClosedByEmployeeId=%' AND l.AfterValue NOT LIKE N'%ClosedByEmployeeId=(none)%' THEN N'HUMAN'
            ELSE N'SYSTEM'
       END AS Bucket,
       CASE
            WHEN l.Action IS NULL THEN N'NO_CLOSING_AUDIT_ROW'
            WHEN l.Action = N'AutoCloseQueueingSystem' AND (l.AfterValue IS NULL OR l.AfterValue NOT LIKE N'%ClosedByEmployeeId=%' OR l.AfterValue LIKE N'%ClosedByEmployeeId=(none)%')
                 THEN N'AutoCloseQueueingSystem (no employee named)'
            ELSE l.Action
       END AS Reason
INTO   #Classified
FROM   #ClosedInPeriod c
LEFT JOIN #LatestClosure l ON l.TicketId = c.TicketId;

-- 1. Reconciliation
SELECT Period = CONCAT(CONVERT(char(10), @FromDay, 23), N' .. ', CONVERT(char(10), @ToDay, 23)),
       TotalClosed   = COUNT(*),
       Human         = SUM(CASE WHEN Bucket = N'HUMAN'  THEN 1 ELSE 0 END),
       AI            = SUM(CASE WHEN Bucket = N'AI'     THEN 1 ELSE 0 END),
       SystemOther   = SUM(CASE WHEN Bucket = N'SYSTEM' THEN 1 ELSE 0 END),
       Difference    = COUNT(*) - SUM(CASE WHEN Bucket IN (N'HUMAN', N'AI', N'SYSTEM') THEN 1 ELSE 0 END)   -- must be 0
FROM   #Classified;

-- 2. System / Other by actual closure reason
SELECT Reason, Tickets = COUNT(*),
       SharePctOfSystemOther = CAST(100.0 * COUNT(*) / NULLIF(SUM(COUNT(*)) OVER (), 0) AS decimal(5,1)),
       FirstClosed = MIN(LatestClosedAtUtc), LastClosed = MAX(LatestClosedAtUtc)
FROM   #Classified
WHERE  Bucket = N'SYSTEM'
GROUP BY Reason
ORDER BY COUNT(*) DESC;

-- 3. Samples (up to 50 per reason)
SELECT TOP (500) Reason, TicketNumber, CurrentDepartmentId, CreatedAtUtc, LatestClosedAtUtc, LatestClosingAction, AfterValue
FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY Reason ORDER BY LatestClosedAtUtc DESC) AS rn FROM #Classified WHERE Bucket = N'SYSTEM') x
WHERE rn <= 50
ORDER BY Reason, LatestClosedAtUtc DESC;

-- 3b. Closed tickets with NO closing audit row (all of them): these cannot be attributed to a person or the AI by any rule.
SELECT c.TicketNumber, c.CurrentDepartmentId, c.CreatedAtUtc, c.LatestClosedAtUtc,
       OtherAuditRowsOnTicket = (SELECT COUNT(*) FROM dbo.AuditEntries ae WHERE ae.EntityType = N'Ticket' AND ae.EntityId = CAST(c.TicketId AS nvarchar(100))),
       LastAuditAction = (SELECT TOP (1) ae.Action FROM dbo.AuditEntries ae WHERE ae.EntityType = N'Ticket' AND ae.EntityId = CAST(c.TicketId AS nvarchar(100)) ORDER BY ae.AuditEntryId DESC)
FROM   #Classified c
WHERE  c.Reason = N'NO_CLOSING_AUDIT_ROW'
ORDER BY c.LatestClosedAtUtc DESC;

-- 4. Status card vs closure card: the Status card counts tickets CREATED in the period (grouped by current status);
--    Total Closed counts tickets CLOSED in the period whatever their creation date.
SELECT
    ClosedAndCreatedInPeriod = (SELECT COUNT(*) FROM dbo.Tickets t
                                WHERE t.TicketStatus = 6 AND t.CreatedAtUtc >= @StartUtc AND t.CreatedAtUtc < @EndUtc
                                  AND (@DepartmentId IS NULL OR t.CurrentDepartmentId = @DepartmentId)),   -- the Status card's "Closed" row
    ClosedInPeriod           = (SELECT COUNT(*) FROM #ClosedInPeriod),                                       -- Total Closed
    ClosedInPeriodCreatedEarlier = (SELECT COUNT(*) FROM #ClosedInPeriod WHERE CreatedAtUtc < @StartUtc),
    ClosedInPeriodCreatedInPeriod = (SELECT COUNT(*) FROM #ClosedInPeriod WHERE CreatedAtUtc >= @StartUtc AND CreatedAtUtc < @EndUtc);

-- 5. Index / size check for the closure counts' audit lookups.
SELECT AuditEntryRows = (SELECT COUNT_BIG(*) FROM dbo.AuditEntries),
       HasEntityIndex = CASE WHEN EXISTS (
            SELECT 1 FROM sys.indexes i
            JOIN sys.index_columns ic1 ON ic1.object_id = i.object_id AND ic1.index_id = i.index_id AND ic1.key_ordinal = 1
            JOIN sys.columns c1 ON c1.object_id = ic1.object_id AND c1.column_id = ic1.column_id AND c1.name = N'EntityType'
            JOIN sys.index_columns ic2 ON ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.key_ordinal = 2
            JOIN sys.columns c2 ON c2.object_id = ic2.object_id AND c2.column_id = ic2.column_id AND c2.name = N'EntityId'
            WHERE i.object_id = OBJECT_ID(N'dbo.AuditEntries')) THEN N'YES' ELSE N'NO - see Optional_TigerCS_PROD_AuditEntries_EntityIndex.sql' END;

DROP TABLE #Classified; DROP TABLE #LatestClosure; DROP TABLE #ClosedInPeriod;
