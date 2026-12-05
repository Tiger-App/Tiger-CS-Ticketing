-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY.
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any change)
-- ## NOT EXECUTED by Claude. Review, then run yourself in SSMS (SQLCMD mode OFF). DRY RUN by default.
-- ############################################################################################
-- Purpose   : fill Tickets.Company for tickets that still have NONE - those created after the AddTicketCompany migration by a build that did not write the
--             column, and those that began in a department with no company and were routed on. Same rule as the application's Management Dashboard grouping
--             (ManagementGroupRules), so persisted data and reporting agree:
--               * Leasing (LCS): a ticket that originated in LCS, or currently sits in LCS with no company, is NOT written - it is reported as Leasing
--                 whatever its Leasing Location, and the column stays free for a future Sabeel / Hermas split.
--               * otherwise the ORIGINATING department decides: CS or COL -> 1 (Tiger Properties), FM -> 2 (Tasleeh);
--               * otherwise the CURRENT department decides, by the same codes;
--               * otherwise the ticket is genuinely unresolved and stays NULL (Unclassified).
-- Safety    : ONLY rows with Company IS NULL are updated (the UPDATE also re-checks it), so no existing company - valid or not - is ever overwritten.
--             No other column, status, owner, SLA, audit or assignment record changes. One transaction, verified, ROLLED BACK when @DryRun = 1.
-- Idempotent: a second run finds nothing left to fill and changes 0 rows.
-- Prerequisite: run Diagnose_TigerCS_PROD_UnclassifiedCompany_ReadOnly.sql first. If production is still on the old build, deploy the new Api/Web build too:
--             otherwise new tickets keep arriving without a Company (the dashboard's reporting rule already resolves them, but the column would stay empty).
--
-- HOW TO RUN (SSMS, connected to TGAESHJDBP02, database TigerCS_Ticketing_Prod):
--   1. Confirm a fresh full backup.   2. Leave @DryRun = 1 and run: read the preview and the counts, expect "DRY RUN SUCCESS".
--   3. Set @DryRun = 0 and run again to COMMIT.   Run as ONE batch (no GO).
-- ROLLBACK after a commit (only touches rows this run filled; ids are in the run's output table dbo.__TicketCompanyBackfill_20261205 if @KeepAudit = 1):
--   UPDATE t SET t.Company = NULL FROM dbo.Tickets t JOIN dbo.__TicketCompanyBackfill_20261205 b ON b.TicketId = t.TicketId WHERE t.Company = b.NewCompany;
-- ############################################################################################

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @DryRun    bit = 1;   -- 1 = apply, verify, ROLL BACK (default).  0 = apply, verify, COMMIT.
DECLARE @KeepAudit bit = 1;   -- 1 = on a real run, keep the ids this run filled in dbo.__TicketCompanyBackfill_20261205 (for the rollback above).

DECLARE @ExpectedServer sysname = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

-- 1. Server + database guard (nothing touched yet)
DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'] on [' + ISNULL(@ServerName, N'?') + N']; this script only runs against ['
             + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50410, @msg, 1;
END;
IF COL_LENGTH(N'dbo.Tickets', N'Company') IS NULL
    THROW 50411, 'ABORTED: dbo.Tickets.Company does not exist - run Deploy_TigerCS_PROD_AddTicketCompany.sql first. Nothing was changed.', 1;
SET @msg = N'Guard passed: [' + @ServerName + N'] / [' + DB_NAME() + N'], DryRun=' + CAST(@DryRun AS nvarchar(1)) + N'.';
PRINT @msg;

BEGIN TRY
    BEGIN TRANSACTION;

    -- 2. Snapshot every ticket that ALREADY has a company (to prove afterwards that none changed) and the row totals.
    CREATE TABLE #Before (TicketId bigint NOT NULL PRIMARY KEY, Company tinyint NOT NULL);
    INSERT INTO #Before (TicketId, Company) SELECT TicketId, Company FROM dbo.Tickets WHERE Company IS NOT NULL;
    DECLARE @TicketsBefore bigint = (SELECT COUNT_BIG(*) FROM dbo.Tickets);
    DECLARE @WithCompanyBefore bigint = (SELECT COUNT_BIG(*) FROM #Before);

    -- 3. The tickets to fill and the company each gets. Leasing and genuinely unresolved tickets are not in the set.
    CREATE TABLE #Plan (TicketId bigint NOT NULL PRIMARY KEY, NewCompany tinyint NOT NULL, DecidedBy varchar(10) NOT NULL, CreatedAtUtc datetime2 NOT NULL);
    INSERT INTO #Plan (TicketId, NewCompany, DecidedBy, CreatedAtUtc)
    SELECT x.TicketId,
           CASE WHEN x.OriginCode IN ('CS','COL') THEN 1 WHEN x.OriginCode = 'FM' THEN 2
                WHEN x.CurrentCode IN ('CS','COL') THEN 1 ELSE 2 END,
           CASE WHEN x.OriginCode IN ('CS','COL','FM') THEN 'ORIGIN' ELSE 'CURRENT' END,
           x.CreatedAtUtc
    FROM (SELECT t.TicketId, t.CreatedAtUtc, UPPER(LTRIM(RTRIM(o.Code))) AS OriginCode, UPPER(LTRIM(RTRIM(c.Code))) AS CurrentCode
          FROM dbo.Tickets t
          JOIN dbo.Departments o ON o.DepartmentId = t.OriginatingDepartmentId
          JOIN dbo.Departments c ON c.DepartmentId = t.CurrentDepartmentId
          WHERE t.Company IS NULL) x
    WHERE x.OriginCode <> 'LCS' AND x.CurrentCode <> 'LCS'
      AND (x.OriginCode IN ('CS','COL','FM') OR x.CurrentCode IN ('CS','COL','FM'));

    -- 4. Preview
    SELECT p.NewCompany, p.DecidedBy, COUNT_BIG(*) AS TicketsToFill, MIN(p.CreatedAtUtc) AS OldestCreatedUtc, MAX(p.CreatedAtUtc) AS NewestCreatedUtc
    FROM #Plan p GROUP BY p.NewCompany, p.DecidedBy ORDER BY p.NewCompany, p.DecidedBy;
    DECLARE @Planned bigint = (SELECT COUNT_BIG(*) FROM #Plan);
    DECLARE @LeftNull bigint = (SELECT COUNT_BIG(*) FROM dbo.Tickets WHERE Company IS NULL) - @Planned;
    SET @msg = N'To fill: ' + CAST(@Planned AS nvarchar(20)) + N' ticket(s). Staying NULL afterwards (Leasing + genuinely unresolved): ' + CAST(@LeftNull AS nvarchar(20)) + N'.';
    PRINT @msg;

    -- 5. Apply. The WHERE re-checks Company IS NULL, so an existing company can never be overwritten, even by a concurrent write.
    UPDATE t SET t.Company = p.NewCompany
    FROM dbo.Tickets t JOIN #Plan p ON p.TicketId = t.TicketId
    WHERE t.Company IS NULL;
    DECLARE @Filled bigint = @@ROWCOUNT;
    SET @msg = N'Filled ' + CAST(@Filled AS nvarchar(20)) + N' ticket(s).';
    PRINT @msg;

    -- 6. Validation (any failure rolls everything back)
    IF (SELECT COUNT_BIG(*) FROM dbo.Tickets) <> @TicketsBefore
        THROW 50412, 'VALIDATION FAILED: the number of tickets changed.', 1;
    IF EXISTS (SELECT 1 FROM #Before b JOIN dbo.Tickets t ON t.TicketId = b.TicketId WHERE t.Company IS NULL OR t.Company <> b.Company)
        THROW 50413, 'VALIDATION FAILED: an existing company assignment was changed.', 1;
    IF (SELECT COUNT_BIG(*) FROM dbo.Tickets WHERE Company IS NOT NULL) <> @WithCompanyBefore + @Filled
        THROW 50414, 'VALIDATION FAILED: the number of tickets with a company does not equal before + filled.', 1;
    IF @Filled > @Planned
        THROW 50415, 'VALIDATION FAILED: more rows were updated than planned.', 1;
    IF EXISTS (SELECT 1 FROM dbo.Tickets t JOIN #Plan p ON p.TicketId = t.TicketId WHERE t.Company IS NULL OR t.Company <> p.NewCompany)
        THROW 50416, 'VALIDATION FAILED: a planned ticket did not receive its planned company.', 1;
    -- No Leasing ticket was written: nothing planned originated in, or sits in, LCS.
    IF EXISTS (SELECT 1 FROM #Plan p JOIN dbo.Tickets t ON t.TicketId = p.TicketId
               JOIN dbo.Departments o ON o.DepartmentId = t.OriginatingDepartmentId JOIN dbo.Departments c ON c.DepartmentId = t.CurrentDepartmentId
               WHERE UPPER(LTRIM(RTRIM(o.Code))) = 'LCS' OR UPPER(LTRIM(RTRIM(c.Code))) = 'LCS')
        THROW 50417, 'VALIDATION FAILED: a Leasing (LCS) ticket was planned for a company.', 1;

    IF @DryRun = 0 AND @KeepAudit = 1 AND @Filled > 0
    BEGIN
        IF OBJECT_ID(N'dbo.__TicketCompanyBackfill_20261205') IS NULL
            CREATE TABLE dbo.__TicketCompanyBackfill_20261205 (TicketId bigint NOT NULL PRIMARY KEY, NewCompany tinyint NOT NULL, DecidedBy varchar(10) NOT NULL, FilledAtUtc datetime2 NOT NULL);
        INSERT INTO dbo.__TicketCompanyBackfill_20261205 (TicketId, NewCompany, DecidedBy, FilledAtUtc)
        SELECT p.TicketId, p.NewCompany, p.DecidedBy, SYSUTCDATETIME() FROM #Plan p
        WHERE NOT EXISTS (SELECT 1 FROM dbo.__TicketCompanyBackfill_20261205 a WHERE a.TicketId = p.TicketId);
    END;

    IF @DryRun = 1
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'DRY RUN SUCCESS - all checks passed inside the transaction, which was ROLLED BACK. Nothing was changed. Set @DryRun = 0 to commit.';
    END
    ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT 'COMMITTED.';
    END;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'FAILED - transaction rolled back, nothing was changed.';
    THROW;
END CATCH;
