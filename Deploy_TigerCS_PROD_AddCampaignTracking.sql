-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY.
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any change)
-- ## NOT EXECUTED against Production. Needs approval; review, then run yourself in SSMS (SQLCMD mode OFF).
-- ############################################################################################
-- Migration : 20261222085439_AddCampaignTracking (EF Core 10.0.11). Same DDL and seed as the EF script AddCampaignTracking.sql, with guards, one transaction and verification.
-- Depends on: 20261201130902_AddTicketCompany.
-- Effect    : ADDS three new tables (CampaignCompanies, CampaignCompanyAccess, GenesysCampaigns), their indexes and six company rows.
--             No existing table, column or row is changed. The integration stays OFF until CampaignTracking:Enabled is set.
-- Idempotent: re-running after success changes nothing.
--
-- HOW TO RUN: take a fresh backup; run with @DryRun = 1 (applies, verifies, ROLLS BACK); read Messages; then set @DryRun = 0 and run again.
-- Run as ONE batch. There is intentionally no GO in this script.
--
-- ROLLBACK (only with the new application build rolled back; campaign mappings and company access are lost): Rollback_AddCampaignTracking.sql
-- ############################################################################################

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @DryRun bit = 1;   -- 1 = apply, verify, ROLL BACK (default).  0 = apply, verify, COMMIT.

DECLARE @MigrationId    nvarchar(150) = N'20261222085439_AddCampaignTracking';
DECLARE @Previous       nvarchar(150) = N'20261201130902_AddTicketCompany';
DECLARE @ProductVersion nvarchar(32)  = N'10.0.11';
DECLARE @ExpectedServer sysname       = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname       = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

-- 1. Server + database protection
DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: this Production script only runs against [' + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50300, @msg, 1;
END;

-- 2. Dependency pre-checks (read-only)
IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
    THROW 50301, 'ABORTED: dbo.__EFMigrationsHistory is missing - wrong database?', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @Previous)
    THROW 50302, 'ABORTED: 20261201130902_AddTicketCompany is not recorded; apply the earlier migrations first.', 1;
IF EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId > @MigrationId)
    THROW 50303, 'ABORTED: __EFMigrationsHistory contains a newer migration. Investigate manually.', 1;
IF OBJECT_ID(N'dbo.Employees', N'U') IS NULL OR OBJECT_ID(N'dbo.Departments', N'U') IS NULL
    THROW 50304, 'ABORTED: dbo.Employees or dbo.Departments is missing - wrong database?', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId)
   AND (OBJECT_ID(N'dbo.CampaignCompanies') IS NOT NULL OR OBJECT_ID(N'dbo.CampaignCompanyAccess') IS NOT NULL OR OBJECT_ID(N'dbo.GenesysCampaigns') IS NOT NULL)
    THROW 50305, 'ABORTED: a campaign table already exists although the migration is not recorded. Not touched.', 1;

-- 3. Apply (single transaction, additive only)
BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.CampaignCompanies', N'U') IS NULL
    BEGIN
        CREATE TABLE [CampaignCompanies] (
            [CampaignCompanyId] int NOT NULL IDENTITY,
            [Name] nvarchar(100) NOT NULL,
            [TicketCompany] tinyint NULL,
            [IsActive] bit NOT NULL,
            CONSTRAINT [PK_CampaignCompanies] PRIMARY KEY ([CampaignCompanyId])
        );
        PRINT 'Created table CampaignCompanies.';
    END;

    IF OBJECT_ID(N'dbo.CampaignCompanyAccess', N'U') IS NULL
    BEGIN
        CREATE TABLE [CampaignCompanyAccess] (
            [CampaignCompanyAccessId] int NOT NULL IDENTITY,
            [EmployeeId] uniqueidentifier NOT NULL,
            [CampaignCompanyId] int NOT NULL,
            [GrantedAtUtc] datetime2 NOT NULL,
            [GrantedByEmployeeId] uniqueidentifier NOT NULL,
            CONSTRAINT [PK_CampaignCompanyAccess] PRIMARY KEY ([CampaignCompanyAccessId]),
            CONSTRAINT [FK_CampaignCompanyAccess_CampaignCompanies_CampaignCompanyId] FOREIGN KEY ([CampaignCompanyId]) REFERENCES [CampaignCompanies] ([CampaignCompanyId]) ON DELETE CASCADE,
            CONSTRAINT [FK_CampaignCompanyAccess_Employees_EmployeeId] FOREIGN KEY ([EmployeeId]) REFERENCES [Employees] ([EmployeeId]) ON DELETE CASCADE
        );
        PRINT 'Created table CampaignCompanyAccess.';
    END;

    IF OBJECT_ID(N'dbo.GenesysCampaigns', N'U') IS NULL
    BEGIN
        CREATE TABLE [GenesysCampaigns] (
            [GenesysCampaignRecordId] int NOT NULL IDENTITY,
            [GenesysCampaignId] nvarchar(64) NOT NULL,
            [Name] nvarchar(200) NULL,
            [Channel] tinyint NOT NULL,
            [DivisionName] nvarchar(200) NULL,
            [Status] nvarchar(40) NULL,
            [CampaignCompanyId] int NULL,
            [Emirate] nvarchar(30) NULL,
            [DepartmentId] int NULL,
            [FirstDiscoveredAtUtc] datetime2 NOT NULL,
            [LastSeenAtUtc] datetime2 NOT NULL,
            [IsMissingFromGenesys] bit NOT NULL,
            [MappedByEmployeeId] uniqueidentifier NULL,
            [MappedAtUtc] datetime2 NULL,
            CONSTRAINT [PK_GenesysCampaigns] PRIMARY KEY ([GenesysCampaignRecordId]),
            CONSTRAINT [FK_GenesysCampaigns_CampaignCompanies_CampaignCompanyId] FOREIGN KEY ([CampaignCompanyId]) REFERENCES [CampaignCompanies] ([CampaignCompanyId]) ON DELETE NO ACTION,
            CONSTRAINT [FK_GenesysCampaigns_Departments_DepartmentId] FOREIGN KEY ([DepartmentId]) REFERENCES [Departments] ([DepartmentId]) ON DELETE NO ACTION
        );
        PRINT 'Created table GenesysCampaigns.';
    END;

    -- The six campaign companies, only into an empty table (dynamic SQL: the table may not exist when the batch compiles).
    EXEC sp_executesql N'
        IF NOT EXISTS (SELECT 1 FROM dbo.CampaignCompanies)
        BEGIN
            SET IDENTITY_INSERT dbo.CampaignCompanies ON;
            INSERT INTO dbo.CampaignCompanies (CampaignCompanyId, IsActive, Name, TicketCompany)
            VALUES (1, 1, N''Tiger Properties'', 1), (2, 1, N''Tasleeh'', 2), (3, 1, N''Sabeel'', 3), (4, 1, N''Hirmas'', 4), (5, 1, N''Holiday Homes'', NULL), (6, 1, N''Samaya'', NULL);
            SET IDENTITY_INSERT dbo.CampaignCompanies OFF;
        END;';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignCompanies_Name' AND object_id = OBJECT_ID(N'dbo.CampaignCompanies'))
        EXEC sp_executesql N'CREATE UNIQUE INDEX [IX_CampaignCompanies_Name] ON [CampaignCompanies] ([Name]);';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignCompanyAccess_CampaignCompanyId' AND object_id = OBJECT_ID(N'dbo.CampaignCompanyAccess'))
        EXEC sp_executesql N'CREATE INDEX [IX_CampaignCompanyAccess_CampaignCompanyId] ON [CampaignCompanyAccess] ([CampaignCompanyId]);';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignCompanyAccess_EmployeeId_CampaignCompanyId' AND object_id = OBJECT_ID(N'dbo.CampaignCompanyAccess'))
        EXEC sp_executesql N'CREATE UNIQUE INDEX [IX_CampaignCompanyAccess_EmployeeId_CampaignCompanyId] ON [CampaignCompanyAccess] ([EmployeeId], [CampaignCompanyId]);';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_GenesysCampaigns_CampaignCompanyId' AND object_id = OBJECT_ID(N'dbo.GenesysCampaigns'))
        EXEC sp_executesql N'CREATE INDEX [IX_GenesysCampaigns_CampaignCompanyId] ON [GenesysCampaigns] ([CampaignCompanyId]);';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_GenesysCampaigns_DepartmentId' AND object_id = OBJECT_ID(N'dbo.GenesysCampaigns'))
        EXEC sp_executesql N'CREATE INDEX [IX_GenesysCampaigns_DepartmentId] ON [GenesysCampaigns] ([DepartmentId]);';

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_GenesysCampaigns_GenesysCampaignId' AND object_id = OBJECT_ID(N'dbo.GenesysCampaigns'))
        EXEC sp_executesql N'CREATE UNIQUE INDEX [IX_GenesysCampaigns_GenesysCampaignId] ON [GenesysCampaigns] ([GenesysCampaignId]);';

    IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId)
        INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES (@MigrationId, @ProductVersion);

    -- 4. Validation (inside the transaction, so any failure rolls everything back)
    IF OBJECT_ID(N'dbo.CampaignCompanies', N'U') IS NULL THROW 50320, 'VALIDATION FAILED: table CampaignCompanies is missing.', 1;
    IF OBJECT_ID(N'dbo.CampaignCompanyAccess', N'U') IS NULL THROW 50320, 'VALIDATION FAILED: table CampaignCompanyAccess is missing.', 1;
    IF OBJECT_ID(N'dbo.GenesysCampaigns', N'U') IS NULL THROW 50320, 'VALIDATION FAILED: table GenesysCampaigns is missing.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignCompanies_Name' AND object_id = OBJECT_ID(N'dbo.CampaignCompanies')) THROW 50321, 'VALIDATION FAILED: index IX_CampaignCompanies_Name is missing.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignCompanyAccess_CampaignCompanyId' AND object_id = OBJECT_ID(N'dbo.CampaignCompanyAccess')) THROW 50321, 'VALIDATION FAILED: index IX_CampaignCompanyAccess_CampaignCompanyId is missing.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CampaignCompanyAccess_EmployeeId_CampaignCompanyId' AND object_id = OBJECT_ID(N'dbo.CampaignCompanyAccess')) THROW 50321, 'VALIDATION FAILED: index IX_CampaignCompanyAccess_EmployeeId_CampaignCompanyId is missing.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_GenesysCampaigns_CampaignCompanyId' AND object_id = OBJECT_ID(N'dbo.GenesysCampaigns')) THROW 50321, 'VALIDATION FAILED: index IX_GenesysCampaigns_CampaignCompanyId is missing.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_GenesysCampaigns_DepartmentId' AND object_id = OBJECT_ID(N'dbo.GenesysCampaigns')) THROW 50321, 'VALIDATION FAILED: index IX_GenesysCampaigns_DepartmentId is missing.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_GenesysCampaigns_GenesysCampaignId' AND object_id = OBJECT_ID(N'dbo.GenesysCampaigns')) THROW 50321, 'VALIDATION FAILED: index IX_GenesysCampaigns_GenesysCampaignId is missing.', 1;
    IF (SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) <> 1
        THROW 50322, 'VALIDATION FAILED: migration not recorded exactly once.', 1;

    IF @DryRun = 1
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'DRY RUN SUCCESS - everything was applied, verified and ROLLED BACK. Set @DryRun = 0 to commit.';
    END
    ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT 'COMMITTED. Migration 20261222085439_AddCampaignTracking applied.';
    END;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'FAILED - transaction rolled back, nothing was changed.';
    THROW;
END CATCH;
