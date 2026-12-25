/*
================================================================================
 Verify_TigerCS_PROD_ManagementDashboard_ReadOnly.sql      (READ-ONLY - SELECT only; temp tables live in tempdb)
 Database : TigerCS_Ticketing_Prod

 Independent check of the Management Dashboard's figures against the database, with the application's own rules:
   company  = ManagementStructure.CompanyIdOf (recorded Sabeel/Hirmas first, then the recorded company inside HCS/SCS, then the department's owner)
   period   = UAE calendar days; received = created in period; closed = Closed now AND latest entry into Closed is in period
   closer   = latest closing audit entry (ClosureAttribution)
 Set @FromDay / @ToDay to the dates shown on the dashboard. Put the service / integration account ids of appsettings into @ServiceAccounts, otherwise
 a closure by one of them is counted here as Human instead of System.
 Result sets
   1  Per company and ALL: every dashboard figure.          2  Checks - every "Difference" column must be 0.
   3  Closed by System / Unknown, by reason.                4  Tickets Closed with NO status-history row (cannot be dated, so no period counts them).
   5  Unclassified tickets by department and status.        6  Resolved tickets awaiting closure, by company and age.
================================================================================
*/
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

DECLARE @ExpectedDb sysname = N'TigerCS_Ticketing_Prod';
IF DB_NAME() <> @ExpectedDb
BEGIN
    DECLARE @m nvarchar(400) = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'], this script is for [' + @ExpectedDb + N'] only.';
    THROW 50520, @m, 1;
END;

DECLARE @FromDay date = DATEADD(DAY, -29, CAST(DATEADD(HOUR, 4, SYSUTCDATETIME()) AS date));  -- dashboard default: last 30 UAE days
DECLARE @ToDay   date = CAST(DATEADD(HOUR, 4, SYSUTCDATETIME()) AS date);
DECLARE @StartUtc datetime2 = DATEADD(HOUR, -4, CAST(@FromDay AS datetime2));
DECLARE @EndUtc   datetime2 = DATEADD(HOUR, -4, CAST(DATEADD(DAY, 1, @ToDay) AS datetime2));
DECLARE @ServiceAccounts TABLE (EmployeeId uniqueidentifier PRIMARY KEY);
-- INSERT INTO @ServiceAccounts VALUES ('00000000-0000-0000-0000-000000000000');

-- Configured companies and departments (only active companies, as the application loads them).
SELECT c.CampaignCompanyId, c.Name, c.TicketCompany, u.DepartmentId, u.RequiresTicketCompany
INTO   #Units
FROM   dbo.CompanyDepartments u JOIN dbo.CampaignCompanies c ON c.CampaignCompanyId = u.CampaignCompanyId
WHERE  c.IsActive = 1;

SELECT DISTINCT CampaignCompanyId, TicketCompany INTO #Recorded FROM #Units x
WHERE  TicketCompany IS NOT NULL AND EXISTS (SELECT 1 FROM #Units y WHERE y.CampaignCompanyId = x.CampaignCompanyId AND y.RequiresTicketCompany = 1);

-- One row per ticket, placed once.
SELECT t.TicketId, t.TicketNumber, t.CurrentDepartmentId, t.TicketStatus, t.SlaState, t.CreatedAtUtc,
       CompanyId = COALESCE(
           (SELECT MIN(r.CampaignCompanyId) FROM #Recorded r WHERE r.TicketCompany = t.Company),
           CASE WHEN t.Company IS NOT NULL AND EXISTS (SELECT 1 FROM #Units u JOIN #Recorded r ON r.CampaignCompanyId = u.CampaignCompanyId
                     WHERE u.RequiresTicketCompany = 0 AND u.DepartmentId = t.CurrentDepartmentId)
                THEN (SELECT MIN(u.CampaignCompanyId) FROM #Units u WHERE u.TicketCompany = t.Company) END,
           (SELECT MIN(u.CampaignCompanyId) FROM #Units u WHERE u.RequiresTicketCompany = 0 AND u.DepartmentId = t.CurrentDepartmentId)),
       ClosedAtUtc = (SELECT MAX(h.OccurredAtUtc) FROM dbo.TicketStatusHistory h WHERE h.TicketId = t.TicketId AND h.Dimension = 1 AND h.NewValue = 6)
INTO   #T
FROM   dbo.Tickets t;

SELECT t.*,
       InReceived = CASE WHEN CreatedAtUtc >= @StartUtc AND CreatedAtUtc < @EndUtc THEN 1 ELSE 0 END,
       InClosed   = CASE WHEN TicketStatus = 6 AND ClosedAtUtc >= @StartUtc AND ClosedAtUtc < @EndUtc THEN 1 ELSE 0 END
INTO   #F FROM #T t;

-- Who closed each ticket of the period.
SELECT f.TicketId,
       Actor = CASE
           WHEN a.Action IS NULL THEN N'Unknown'
           WHEN a.OccurredAtUtc < left_.AtUtc THEN N'Unknown'
           WHEN a.Action = N'AutoCloseByAi' THEN N'Ai'
           WHEN a.Action IN (N'AutoCloseCustomerInactivity', N'AutoCloseDocumentDelivery', N'AutoCloseAiOnlyTimeout') THEN N'System'
           WHEN a.Action = N'AutoCloseQueueingSystem' AND (a.AfterValue IS NULL OR a.AfterValue NOT LIKE N'%ClosedByEmployeeId=%'
                OR a.AfterValue LIKE N'%ClosedByEmployeeId=(none)%') THEN N'Unknown'
           WHEN a.ActorEmployeeId IS NULL THEN N'Unknown'
           WHEN EXISTS (SELECT 1 FROM @ServiceAccounts s WHERE s.EmployeeId = a.ActorEmployeeId) THEN N'System'
           ELSE N'Human' END,
       Reason = ISNULL(a.Action, N'NO_CLOSING_AUDIT_ROW')
INTO   #C
FROM   #F f
OUTER APPLY (SELECT TOP (1) e.Action, e.ActorEmployeeId, e.AfterValue, e.OccurredAtUtc FROM dbo.AuditEntries e
             WHERE e.EntityType = N'Ticket' AND e.EntityId = CAST(f.TicketId AS nvarchar(100))
               AND e.Action IN (N'Close', N'AutoCloseByAi', N'AutoCloseCustomerInactivity', N'AutoCloseDocumentDelivery',
                                N'AutoCloseAiOnlyTimeout', N'AutoCloseQueueingSystem')
             ORDER BY e.AuditEntryId DESC) a
OUTER APPLY (SELECT AtUtc = MAX(h.OccurredAtUtc) FROM dbo.TicketStatusHistory h
             WHERE h.TicketId = f.TicketId AND h.Dimension = 1 AND h.OldValue = 6 AND h.NewValue <> 6) left_
WHERE  f.InClosed = 1;

-- 1. Every figure, per company and in total.
SELECT Company = CASE WHEN GROUPING(f.CompanyId) = 1 THEN N'ALL COMPANIES' ELSE ISNULL(MAX(c.Name), N'Unclassified') END,
       Received           = SUM(f.InReceived),
       ReceivedNowClosed  = SUM(CASE WHEN f.InReceived = 1 AND f.TicketStatus = 6 THEN 1 ELSE 0 END),
       ReceivedStillOpen  = SUM(CASE WHEN f.InReceived = 1 AND f.TicketStatus IN (1,2,3,4) THEN 1 ELSE 0 END),
       ReceivedResolved   = SUM(CASE WHEN f.InReceived = 1 AND f.TicketStatus = 5 THEN 1 ELSE 0 END),
       Closed             = SUM(f.InClosed),
       Human              = SUM(CASE WHEN x.Actor = N'Human' THEN 1 ELSE 0 END),
       AI                 = SUM(CASE WHEN x.Actor = N'Ai' THEN 1 ELSE 0 END),
       SystemClosed       = SUM(CASE WHEN x.Actor = N'System' THEN 1 ELSE 0 END),
       UnknownCloser      = SUM(CASE WHEN x.Actor = N'Unknown' THEN 1 ELSE 0 END),
       OpenBacklog        = SUM(CASE WHEN f.TicketStatus IN (1,2,3,4) THEN 1 ELSE 0 END),
       SlaBreached        = SUM(CASE WHEN f.TicketStatus IN (1,2,3,4) AND f.SlaState = 4 THEN 1 ELSE 0 END),
       AwaitingClosure    = SUM(CASE WHEN f.TicketStatus = 5 THEN 1 ELSE 0 END)
FROM   #F f
LEFT JOIN #C x ON x.TicketId = f.TicketId
LEFT JOIN (SELECT DISTINCT CampaignCompanyId, Name FROM #Units) c ON c.CampaignCompanyId = f.CompanyId
GROUP BY GROUPING SETS ((f.CompanyId), ())
ORDER BY GROUPING(f.CompanyId), f.CompanyId;

-- 2. Checks: each Difference must be 0.
SELECT ReceivedDifference = SUM(f.InReceived) - SUM(CASE WHEN f.InReceived = 1 AND f.TicketStatus BETWEEN 1 AND 6 THEN 1 ELSE 0 END),
       ClosedDifference   = SUM(f.InClosed) - (SELECT COUNT(*) FROM #C),
       TicketRowDifference = COUNT(*) - (SELECT COUNT(*) FROM dbo.Tickets),
       DuplicateRows      = COUNT(*) - COUNT(DISTINCT f.TicketId)
FROM   #F f;

-- 3. Closed by System / Unknown, by reason.
SELECT Actor, Reason, Tickets = COUNT(*) FROM #C WHERE Actor IN (N'System', N'Unknown') GROUP BY Actor, Reason ORDER BY COUNT(*) DESC;

-- 4. Closed now, but no history row says when.
SELECT TicketNumber, CurrentDepartmentId, CreatedAtUtc FROM #T WHERE TicketStatus = 6 AND ClosedAtUtc IS NULL ORDER BY CreatedAtUtc DESC;

-- 5. Unclassified tickets by department and status.
SELECT d.Name AS Department, f.TicketStatus, Tickets = COUNT(*), ReceivedInPeriod = SUM(f.InReceived), ClosedInPeriod = SUM(f.InClosed)
FROM   #F f JOIN dbo.Departments d ON d.DepartmentId = f.CurrentDepartmentId
WHERE  f.CompanyId IS NULL
GROUP BY d.Name, f.TicketStatus ORDER BY d.Name, f.TicketStatus;

-- 6. Resolved, never closed.
SELECT Company = ISNULL(c.Name, N'Unclassified'), Tickets = COUNT(*),
       OlderThan7Days = SUM(CASE WHEN t.CreatedAtUtc < DATEADD(DAY, -7, SYSUTCDATETIME()) THEN 1 ELSE 0 END), OldestCreatedUtc = MIN(t.CreatedAtUtc)
FROM   #T t LEFT JOIN (SELECT DISTINCT CampaignCompanyId, Name FROM #Units) c ON c.CampaignCompanyId = t.CompanyId
WHERE  t.TicketStatus = 5 GROUP BY c.Name ORDER BY COUNT(*) DESC;

DROP TABLE #C; DROP TABLE #F; DROP TABLE #T; DROP TABLE #Recorded; DROP TABLE #Units;
