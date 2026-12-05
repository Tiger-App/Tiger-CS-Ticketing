-- ############################################################################################
-- ## TigerCS PRODUCTION - READ ONLY diagnostic. Changes nothing (SELECT only). NOT EXECUTED by Claude.
-- ## Server   : TGAESHJDBP02    Database : TigerCS_Ticketing_Prod   (anything else aborts)
-- ## Question : why does the Management Dashboard "Unclassified" drill-down hold tickets of CS / COL / FM?
-- ## Run in SSMS and read each result set. Interpretation notes are above each query.
-- ############################################################################################
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

IF DB_NAME() <> N'TigerCS_Ticketing_Prod' OR UPPER(CAST(@@SERVERNAME AS sysname)) NOT LIKE N'TGAESHJDBP02%'
    THROW 50400, 'ABORTED: this diagnostic only runs against TigerCS_Ticketing_Prod on TGAESHJDBP02. Nothing was changed.', 1;

-- Migration commit: 2026-12-05 10:37 UAE (UTC+4) = 06:37 UTC.
DECLARE @CutoverUtc datetime2 = '2026-12-05T06:37:00';

-- 1. Is the running build populating Company? If the NEWEST ticket that has a Company was created BEFORE the cutover while tickets keep arriving without one,
--    production is still running a build that never writes Tickets.Company (the column exists, the old code ignores it).
SELECT  SUM(CASE WHEN Company IS NOT NULL THEN 1 ELSE 0 END)                       AS WithCompany,
        SUM(CASE WHEN Company IS NULL THEN 1 ELSE 0 END)                           AS WithoutCompany,
        MAX(CASE WHEN Company IS NOT NULL THEN CreatedAtUtc END)                   AS NewestTicketWithCompanyUtc,
        MAX(CASE WHEN Company IS NULL THEN CreatedAtUtc END)                       AS NewestTicketWithoutCompanyUtc
FROM dbo.Tickets;

-- 2. Created AFTER the cutover, by day: with vs without a Company. A day with 0 "WithCompany" while CS/COL/FM tickets exist = old build still live that day.
SELECT  CAST(DATEADD(HOUR, 4, CreatedAtUtc) AS date) AS UaeDay,
        SUM(CASE WHEN Company IS NOT NULL THEN 1 ELSE 0 END) AS WithCompany,
        SUM(CASE WHEN Company IS NULL THEN 1 ELSE 0 END)     AS WithoutCompany
FROM dbo.Tickets WHERE CreatedAtUtc >= @CutoverUtc
GROUP BY CAST(DATEADD(HOUR, 4, CreatedAtUtc) AS date) ORDER BY UaeDay;

-- 3. The Unclassified tickets by ORIGINATING vs CURRENT department. The drill-down shows the CURRENT department; the migration backfill and creation use the
--    ORIGINATING one. A row like origin = CC/REG/other, current = FM/CS/COL means "began in a department with no company, then was routed" - not an old-build
--    problem. A row like origin = CS/COL/FM means the company was simply never written (old build, or created before the migration and missed by it).
SELECT  UPPER(LTRIM(RTRIM(o.Code))) AS OriginatingCode, UPPER(LTRIM(RTRIM(c.Code))) AS CurrentCode,
        SUM(CASE WHEN t.CreatedAtUtc <  @CutoverUtc THEN 1 ELSE 0 END) AS CreatedBeforeCutover,
        SUM(CASE WHEN t.CreatedAtUtc >= @CutoverUtc THEN 1 ELSE 0 END) AS CreatedAfterCutover,
        COUNT_BIG(*) AS Total
FROM dbo.Tickets t
JOIN dbo.Departments o ON o.DepartmentId = t.OriginatingDepartmentId
JOIN dbo.Departments c ON c.DepartmentId = t.CurrentDepartmentId
WHERE t.Company IS NULL
GROUP BY UPPER(LTRIM(RTRIM(o.Code))), UPPER(LTRIM(RTRIM(c.Code)))
ORDER BY Total DESC;

-- 4. What the corrective script would do to each of those tickets (same rule as the application's reporting rule):
--    LCS (origin, or current when no company) -> stays NULL, reported as Leasing; origin CS/COL/FM decides; otherwise current CS/COL/FM decides; else unresolved.
WITH x AS (
    SELECT t.TicketId, t.CreatedAtUtc,
           UPPER(LTRIM(RTRIM(o.Code))) AS OriginCode, UPPER(LTRIM(RTRIM(c.Code))) AS CurrentCode
    FROM dbo.Tickets t
    JOIN dbo.Departments o ON o.DepartmentId = t.OriginatingDepartmentId
    JOIN dbo.Departments c ON c.DepartmentId = t.CurrentDepartmentId
    WHERE t.Company IS NULL)
SELECT  CASE WHEN OriginCode = 'LCS' OR CurrentCode = 'LCS' THEN 'Leasing (no write; Leasing Location kept for later)'
             WHEN OriginCode IN ('CS','COL') THEN 'Tiger Properties (origin)'
             WHEN OriginCode = 'FM' THEN 'Tasleeh (origin)'
             WHEN CurrentCode IN ('CS','COL') THEN 'Tiger Properties (current department)'
             WHEN CurrentCode = 'FM' THEN 'Tasleeh (current department)'
             ELSE 'Genuinely unresolved (stays Unclassified)' END AS Outcome,
        COUNT_BIG(*) AS Tickets,
        SUM(CASE WHEN CreatedAtUtc >= @CutoverUtc THEN 1 ELSE 0 END) AS CreatedAfterCutover
FROM x GROUP BY CASE WHEN OriginCode = 'LCS' OR CurrentCode = 'LCS' THEN 'Leasing (no write; Leasing Location kept for later)'
             WHEN OriginCode IN ('CS','COL') THEN 'Tiger Properties (origin)'
             WHEN OriginCode = 'FM' THEN 'Tasleeh (origin)'
             WHEN CurrentCode IN ('CS','COL') THEN 'Tiger Properties (current department)'
             WHEN CurrentCode = 'FM' THEN 'Tasleeh (current department)'
             ELSE 'Genuinely unresolved (stays Unclassified)' END
ORDER BY Tickets DESC;

-- 5. Existing assignments the corrective script must never touch (consistency check: a Company that disagrees with its originating department is reported, not changed).
SELECT  t.Company, UPPER(LTRIM(RTRIM(o.Code))) AS OriginatingCode, COUNT_BIG(*) AS Tickets
FROM dbo.Tickets t JOIN dbo.Departments o ON o.DepartmentId = t.OriginatingDepartmentId
WHERE t.Company IS NOT NULL GROUP BY t.Company, UPPER(LTRIM(RTRIM(o.Code))) ORDER BY t.Company, Tickets DESC;
