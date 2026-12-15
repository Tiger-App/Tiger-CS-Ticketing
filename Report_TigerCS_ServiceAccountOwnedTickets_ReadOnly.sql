/*
================================================================================
 Report_TigerCS_ServiceAccountOwnedTickets_ReadOnly.sql          (SELECT ONLY - NO WRITES)
 Database : TigerCS_Ticketing_Prod

 WHY: a service / integration account (Queueing System, Genesys, Collections integration) is never a ticket owner.  Production ticket TG-CS-20261214-0009
      was owned by the "Queueing System" account for ~18h.  The application now refuses to assign to these accounts; this report lists the tickets that were
      ALREADY assigned to one BEFORE the fix, so people can review them.  It does NOT reassign, close or change anything.

 INPUT: the service identities are configuration, not data (Authorization:ServiceIdentity:EmployeeIds, Collections:Authorization:IntegrationEmployeeIds,
        QueueingIntegration:ServiceAccountEmployeeId).  Paste the ids into @ServiceIds.  The known Queueing System account is pre-filled.
        Section 1 shows evidence of accounts you may have forgotten (it never adds anything to the list by itself).

 NOTHING IS CHANGED: SELECTs and a table variable only; READ UNCOMMITTED; no customer name / phone / e-mail is selected.
 Codes: TicketStatus 1 Open,2 InProgress,3 PendingCustomer,4 PendingThirdParty,5 Resolved,6 Closed
================================================================================
*/
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @ExpectedDb sysname = N'TigerCS_Ticketing_Prod';
IF DB_NAME() <> @ExpectedDb
BEGIN
    DECLARE @m nvarchar(400) = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'], this script is for [' + @ExpectedDb + N'] only.';
    THROW 50700, @m, 1;
END;

-- ------------------------------------------------ PASTE FROM CONFIGURATION (the only input) ---------------------------------------------
DECLARE @ServiceIds TABLE (EmployeeId uniqueidentifier NOT NULL PRIMARY KEY, Source varchar(60) NOT NULL);
INSERT @ServiceIds VALUES ('AB784649-DDBE-473A-78E9-08DF45397108', 'QueueingIntegration:ServiceAccountEmployeeId (seen in prod)');
--   INSERT @ServiceIds VALUES ('00000000-0000-0000-0000-000000000000', 'Authorization:ServiceIdentity:EmployeeIds');
--   INSERT @ServiceIds VALUES ('00000000-0000-0000-0000-000000000000', 'Collections:Authorization:IntegrationEmployeeIds');
-- ----------------------------------------------------------------------------------------------------------------------------------------

-- 1. EVIDENCE of integration accounts that are not in the list above (creators of Queueing tickets, display-name match).  Check them against the configuration.
SELECT 'EVIDENCE' AS Section, e.EmployeeId, e.DisplayName,
       CASE WHEN s.EmployeeId IS NULL THEN 'NOT IN @ServiceIds - check configuration' ELSE 'listed' END AS ListStatus,
       (SELECT COUNT(*) FROM dbo.Tickets t WHERE t.CreatedByEmployeeId = e.EmployeeId AND t.IntegrationSource = N'QueueingSystem') AS QueueingTicketsCreated
FROM dbo.Employees e LEFT JOIN @ServiceIds s ON s.EmployeeId = e.EmployeeId
WHERE s.EmployeeId IS NOT NULL
   OR e.DisplayName LIKE N'%Queueing%' OR e.DisplayName LIKE N'%Genesys%' OR e.DisplayName LIKE N'%Integration%'
   OR EXISTS (SELECT 1 FROM dbo.Tickets t WHERE t.CreatedByEmployeeId = e.EmployeeId AND t.IntegrationSource = N'QueueingSystem');

-- 2. SUMMARY: tickets currently owned by a service account.
SELECT 'SUMMARY' AS Section, s.EmployeeId, e.DisplayName,
       SUM(CASE WHEN t.TicketStatus NOT IN (5, 6) THEN 1 ELSE 0 END) AS OpenTicketsOwned,
       SUM(CASE WHEN t.TicketStatus IN (5, 6) THEN 1 ELSE 0 END) AS ResolvedOrClosedOwned,
       COUNT(t.TicketId) AS Total
FROM @ServiceIds s
JOIN dbo.Employees e ON e.EmployeeId = s.EmployeeId
LEFT JOIN dbo.Tickets t ON t.CurrentOwnerEmployeeId = s.EmployeeId
GROUP BY s.EmployeeId, e.DisplayName;

-- 3. DETAIL: every ticket owned by a service account right now, open ones first, longest-held first.
SELECT 'OWNED_NOW' AS Section, t.TicketId, t.TicketNumber, t.TicketStatus, t.CurrentDepartmentId, d.Code AS DeptCode,
       t.CurrentOwnerEmployeeId, oe.DisplayName AS OwnerName, s.Source AS ServiceIdSource,
       t.IntegrationSource, t.CreatedAtUtc,
       a.AssignedAtUtc AS OwnedSinceUtc,
       DATEDIFF(HOUR, a.AssignedAtUtc, SYSUTCDATETIME()) AS HoursOwned,
       a.AssigningActorEmployeeId, ab.DisplayName AS AssignedByName
FROM dbo.Tickets t
JOIN @ServiceIds s ON s.EmployeeId = t.CurrentOwnerEmployeeId
LEFT JOIN dbo.Employees oe ON oe.EmployeeId = t.CurrentOwnerEmployeeId
LEFT JOIN dbo.Departments d ON d.DepartmentId = t.CurrentDepartmentId
OUTER APPLY (SELECT TOP (1) x.AssignedAtUtc, x.AssigningActorEmployeeId FROM dbo.TicketAssignments x
             WHERE x.TicketId = t.TicketId AND x.AssignedEmployeeId = t.CurrentOwnerEmployeeId
             ORDER BY x.TicketAssignmentId DESC) a
LEFT JOIN dbo.Employees ab ON ab.EmployeeId = a.AssigningActorEmployeeId
ORDER BY CASE WHEN t.TicketStatus IN (5, 6) THEN 1 ELSE 0 END, a.AssignedAtUtc;

-- 4. HISTORY: tickets that were ASSIGNED to a service account at some point and have since moved on (like TG-CS-20261214-0009 after 12-15 06:13).
SELECT 'EVER_ASSIGNED' AS Section, t.TicketId, t.TicketNumber, t.TicketStatus, t.CurrentOwnerEmployeeId, coe.DisplayName AS CurrentOwnerName,
       a.AssignedEmployeeId AS ServiceAccountId, a.AssignedDepartmentId, a.AssignedAtUtc, a.SupersededAtUtc, a.IsCurrent,
       DATEDIFF(MINUTE, a.AssignedAtUtc, COALESCE(a.SupersededAtUtc, SYSUTCDATETIME())) AS MinutesHeld
FROM dbo.TicketAssignments a
JOIN @ServiceIds s ON s.EmployeeId = a.AssignedEmployeeId
JOIN dbo.Tickets t ON t.TicketId = a.TicketId
LEFT JOIN dbo.Employees coe ON coe.EmployeeId = t.CurrentOwnerEmployeeId
ORDER BY a.AssignedAtUtc DESC;
