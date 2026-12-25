-- TigerCS - READ ONLY review (SELECT only). NOT EXECUTED by Claude.
-- Lists the tickets that were Unclassified on the Management Dashboard before the "all Leasing is Sabeel" reporting rule, and what the rule now does with each.
-- "Leasing" = originating or current department LCS, or a request type of LCS (the application's rule). Rows marked "Stays Unclassified" need a person to read them.
-- The dashboard's Received figure counts tickets CREATED in the selected UAE days: set @From / @To to that period to match it.
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @From date = DATEADD(DAY, -29, CAST(DATEADD(HOUR, 4, SYSUTCDATETIME()) AS date));
DECLARE @To date = CAST(DATEADD(HOUR, 4, SYSUTCDATETIME()) AS date);

SELECT  t.TicketNumber,
        CASE WHEN o.Code = 'LCS' OR c.Code = 'LCS' OR r.DepartmentId IN (SELECT DepartmentId FROM dbo.Departments WHERE Code = 'LCS')
             THEN 'Leasing - now under Sabeel' ELSE 'Stays Unclassified' END AS Result,
        o.Code AS OriginatingDepartment, c.Code AS CurrentDepartment, r.Name AS RequestType,
        DATEADD(HOUR, 4, t.CreatedAtUtc) AS CreatedUae, t.TicketStatus, t.RequestSummary
FROM dbo.Tickets t
JOIN dbo.Departments o ON o.DepartmentId = t.OriginatingDepartmentId
JOIN dbo.Departments c ON c.DepartmentId = t.CurrentDepartmentId
LEFT JOIN dbo.RequestTypes r ON r.RequestTypeId = t.RequestTypeId
WHERE (t.Company IS NULL OR t.Company NOT IN (3, 4))          -- no recorded Sabeel (3) / Hirmas (4)
  AND NOT EXISTS (SELECT 1 FROM dbo.CompanyDepartments u JOIN dbo.CampaignCompanies k ON k.CampaignCompanyId = u.CampaignCompanyId
                  WHERE k.IsActive = 1 AND u.RequiresTicketCompany = 0 AND u.DepartmentId = t.CurrentDepartmentId)
  AND CAST(DATEADD(HOUR, 4, t.CreatedAtUtc) AS date) BETWEEN @From AND @To
ORDER BY Result, t.CreatedAtUtc;
