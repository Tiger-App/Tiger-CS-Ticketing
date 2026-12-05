-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY.
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any change)
-- ## NOT EXECUTED by Claude. Review, then run yourself in SSMS (SQLCMD mode OFF).
-- ############################################################################################
-- Migration : 20261201130902_AddTicketCompany (EF Core 10.0.11)
--             Same ALTER TABLE ... ADD / CREATE INDEX as the EF-generated script AddTicketCompany.sql, wrapped in guards, one transaction and verification,
--             plus the historical backfill below. Management Dashboard: the group company is persisted on the ticket.
-- Depends on: 20261126175759_AddQueueingTicketTypeName (must already be in __EFMigrationsHistory).
-- Effect    : adds ONE NULLABLE column to dbo.Tickets: Company tinyint NULL (1 = Tiger Properties, 2 = Tasleeh, 3 = Sabeel, 4 = Hermas; NULL = Unclassified)
--             and the index IX_Tickets_Company.
-- Backfill  : ONLY tickets whose ORIGINATING department code is CS or COL (-> 1) or FM (-> 2) get a company. Nothing else is touched: Leasing (LCS) and every
--             other department stay NULL (Unclassified) - no CRM project, property or customer data is used, and no company is ever guessed. An authorized user
--             confirms a Leasing ticket's location (Sharjah / Dubai) from the ticket itself. No other column, ticket status, owner or audit record changes.
-- Idempotent: re-running after success changes nothing (the backfill only fills rows still NULL).
-- Application: deploy the new TigerCS.Api and TigerCS.Web builds AFTER this script commits. The previous build ignores the column.
--
-- HOW TO RUN (SSMS, connected to TGAESHJDBP02, database TigerCS_Ticketing_Prod):
--   1. Take / confirm a fresh full backup first.
--   2. Leave @DryRun = 1 and run. Everything is applied in a transaction, verified, then ROLLED BACK.
--   3. Read Messages: guard passed, all checks OK, "DRY RUN SUCCESS", row counts unchanged.
--   4. Set @DryRun = 0 and run again to COMMIT.
-- Run as ONE batch. There is intentionally no GO in this script.
--
-- ROLLBACK (only if ever needed; run ONLY after the new application build is stopped / rolled back, because the column then holds data):
--   BEGIN TRAN;
--     DROP INDEX IX_Tickets_Company ON dbo.Tickets;
--     ALTER TABLE dbo.Tickets DROP COLUMN Company;
--     DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261201130902_AddTicketCompany';
--   COMMIT;
-- ############################################################################################

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;   -- fail fast instead of blocking the application if the table is busy

DECLARE @DryRun bit = 1;   -- 1 = apply, verify, ROLL BACK (default).  0 = apply, verify, COMMIT.
DECLARE @Committed bit = 0;

DECLARE @MigrationId    nvarchar(150) = N'20261201130902_AddTicketCompany';
DECLARE @Previous       nvarchar(150) = N'20261126175759_AddQueueingTicketTypeName';
DECLARE @ProductVersion nvarchar(32)  = N'10.0.11';
DECLARE @ExpectedServer sysname       = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname       = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

-- 1. Server + database protection (nothing has been touched yet)
DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: connected to database [' + ISNULL(DB_NAME(), N'?') + N'] on server [' + ISNULL(@ServerName, N'?')
             + N']; this Production script only runs against [' + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50300, @msg, 1;
END;
SET @msg = N'Guard passed: server [' + @ServerName + N'], database [' + DB_NAME() + N'], DryRun=' + CAST(@DryRun AS nvarchar(1)) + N'.';
PRINT @msg;

-- 2. Dependency / schema pre-checks (read-only)
IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
    THROW 50301, 'ABORTED: dbo.__EFMigrationsHistory is missing - wrong database?', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @Previous)
    THROW 50302, 'ABORTED: 20261126175759_AddQueueingTicketTypeName is not recorded in __EFMigrationsHistory; apply the earlier migrations first.', 1;
IF EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId > @MigrationId)
    THROW 50303, 'ABORTED: __EFMigrationsHistory contains a migration newer than 20261201130902_AddTicketCompany. Investigate manually.', 1;
IF OBJECT_ID(N'dbo.Tickets', N'U') IS NULL OR OBJECT_ID(N'dbo.Departments', N'U') IS NULL
    THROW 50304, 'ABORTED: dbo.Tickets or dbo.Departments is missing - wrong database?', 1;
IF EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Tickets') AND c.name = N'Company')
   AND NOT EXISTS (
      SELECT 1 FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
      WHERE c.object_id = OBJECT_ID(N'dbo.Tickets') AND c.name = N'Company'
        AND t.name = N'tinyint' AND c.is_nullable = 1 AND c.is_identity = 0 AND c.is_computed = 0)
    THROW 50305, 'ABORTED: dbo.Tickets.Company already exists with a different shape. Not touched.', 1;

-- 3. Before-snapshot of row counts (must stay untouched)
DECLARE @Tickets bigint = (SELECT COUNT_BIG(*) FROM dbo.Tickets);
DECLARE @Departments bigint = (SELECT COUNT_BIG(*) FROM dbo.Departments);
DECLARE @HistoryBefore bigint = (SELECT COUNT_BIG(*) FROM dbo.__EFMigrationsHistory);
DECLARE @AlreadyRecorded bit = CASE WHEN EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) THEN 1 ELSE 0 END;
DECLARE @ColExisting bit = CASE WHEN COL_LENGTH(N'dbo.Tickets', N'Company') IS NULL THEN 0 ELSE 1 END;
SET @msg = N'Pre-state: column present=' + CAST(@ColExisting AS nvarchar(1)) + N', migration recorded=' + CAST(@AlreadyRecorded AS nvarchar(1))
         + N', Tickets rows=' + CAST(@Tickets AS nvarchar(20)) + N'.';
PRINT @msg;

-- 4. Apply (single transaction, additive only; the backfill touches only the new column)
BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.Tickets', N'Company') IS NULL
    BEGIN
        ALTER TABLE dbo.Tickets ADD Company tinyint NULL;
        PRINT 'Added column Company.';
    END
    ELSE PRINT 'Column Company already exists with the expected shape - not added again.';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Tickets_Company' AND object_id = OBJECT_ID(N'dbo.Tickets'))
    BEGIN
        EXEC sp_executesql N'CREATE INDEX IX_Tickets_Company ON dbo.Tickets (Company);';
        PRINT 'Created index IX_Tickets_Company.';
    END
    ELSE PRINT 'Index IX_Tickets_Company already exists - not created again.';

    -- Historical backfill by ORIGINATING department code only (dynamic SQL: after a DRY RUN the column was rolled back, so a plain reference would not compile).
    DECLARE @Backfilled bigint = 0;
    EXEC sp_executesql N'
        UPDATE t SET t.Company = CASE UPPER(LTRIM(RTRIM(d.Code))) WHEN ''CS'' THEN 1 WHEN ''COL'' THEN 1 WHEN ''FM'' THEN 2 END
        FROM dbo.Tickets t
        INNER JOIN dbo.Departments d ON d.DepartmentId = t.OriginatingDepartmentId
        WHERE t.Company IS NULL AND UPPER(LTRIM(RTRIM(d.Code))) IN (''CS'', ''COL'', ''FM'');
        SET @n = @@ROWCOUNT;', N'@n bigint OUTPUT', @n = @Backfilled OUTPUT;
    SET @msg = N'Backfilled ' + CAST(@Backfilled AS nvarchar(20)) + N' ticket(s) from CS / COL / FM originating departments. Leasing and other departments stay NULL.';
    PRINT @msg;

    IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId)
    BEGIN
        INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES (@MigrationId, @ProductVersion);
        PRINT 'Recorded migration in __EFMigrationsHistory.';
    END
    ELSE PRINT 'Migration already recorded in __EFMigrationsHistory - not inserted again.';

    -- 5. Validation (inside the transaction, so any failure rolls everything back)
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
        WHERE c.object_id = OBJECT_ID(N'dbo.Tickets') AND c.name = N'Company' AND t.name = N'tinyint' AND c.is_nullable = 1)
        THROW 50320, 'VALIDATION FAILED: Tickets.Company has the wrong shape.', 1;
    IF (SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) <> 1
        THROW 50321, 'VALIDATION FAILED: migration not recorded exactly once.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId AND ProductVersion = @ProductVersion)
        THROW 50322, 'VALIDATION FAILED: migration recorded with an unexpected ProductVersion.', 1;
    IF (SELECT COUNT_BIG(*) FROM dbo.__EFMigrationsHistory) <> @HistoryBefore + CASE WHEN @AlreadyRecorded = 1 THEN 0 ELSE 1 END
        THROW 50323, 'VALIDATION FAILED: unexpected change in __EFMigrationsHistory row count.', 1;
    IF (SELECT COUNT_BIG(*) FROM dbo.Tickets) <> @Tickets OR (SELECT COUNT_BIG(*) FROM dbo.Departments) <> @Departments
        THROW 50324, 'VALIDATION FAILED: an existing table changed its row count.', 1;
    -- Only on the run that adds the column: every company the backfill wrote must be the one its originating department decides, and no Leasing / other ticket has one.
    -- (After go-live a person may legitimately set a company, e.g. a Leasing location, so a later re-run must not judge those rows.)
    IF @ColExisting = 0
    BEGIN
        DECLARE @WrongCompany bigint;
        EXEC sp_executesql N'
            SELECT @w = COUNT_BIG(*) FROM dbo.Tickets t INNER JOIN dbo.Departments d ON d.DepartmentId = t.OriginatingDepartmentId
            WHERE t.Company IS NOT NULL AND NOT ((UPPER(LTRIM(RTRIM(d.Code))) IN (''CS'', ''COL'') AND t.Company = 1) OR (UPPER(LTRIM(RTRIM(d.Code))) = ''FM'' AND t.Company = 2));',
            N'@w bigint OUTPUT', @w = @WrongCompany OUTPUT;
        IF @WrongCompany <> 0
            THROW 50325, 'VALIDATION FAILED: a ticket has a company that its originating department does not decide (Leasing and other departments must stay NULL).', 1;
    END;

    IF @DryRun = 1
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'DRY RUN SUCCESS - schema, migration-history, backfill-scope and row-count checks passed inside the transaction, which was ROLLED BACK. Nothing was changed. Set @DryRun = 0 to commit.';
    END
    ELSE
    BEGIN
        COMMIT TRANSACTION;
        SET @Committed = 1;
        PRINT 'COMMITTED. Migration 20261201130902_AddTicketCompany applied to TigerCS_Ticketing_Prod.';
    END;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'FAILED - transaction rolled back, nothing was changed.';
    THROW;
END CATCH;

-- 6. Post-commit verification (read-only). Runs ONLY when @DryRun = 0 AND the commit succeeded.
IF @DryRun = 0 AND @Committed = 1
BEGIN
    SELECT TOP 3 MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId DESC;   -- expect ...AddTicketCompany on top
    SELECT c.name AS ColumnName, t.name AS TypeName, c.is_nullable FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Tickets') AND c.name = N'Company';   -- expect 1 row: tinyint, is_nullable = 1
    EXEC sp_executesql N'SELECT Company, COUNT_BIG(*) AS Tickets FROM dbo.Tickets GROUP BY Company ORDER BY Company;';   -- 1 Tiger Properties, 2 Tasleeh, NULL Unclassified (all Leasing)
END;
