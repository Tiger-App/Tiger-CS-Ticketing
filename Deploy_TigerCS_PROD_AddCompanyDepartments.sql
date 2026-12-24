-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY.
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any change)
-- ## NOT EXECUTED by Claude, and not tested against SQL Server. Review, then run yourself in SSMS (SQLCMD mode OFF).
-- ############################################################################################
-- Migration : 20261224060103_AddCompanyDepartments
-- Depends on: 20261222085439_AddCampaignTracking (the CampaignCompanies table).
-- Effect    : adds ONE table, CompanyDepartments (which departments each company is reported through on the Management Dashboard), and fills it
--             from the departments that already exist. No ticket, assignment, permission or other existing row is read or changed.
-- Before    : the new Api/Web build needs this table. Run this script FIRST, then deploy.
-- HOW TO RUN: confirm a fresh backup; leave @DryRun = 1 and expect "DRY RUN SUCCESS" and the listed rows; set @DryRun = 0 to commit.
-- ROLLBACK  : stop / roll back the new application build, then
--             DROP TABLE dbo.CompanyDepartments; DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261224060103_AddCompanyDepartments';
-- ############################################################################################

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @DryRun bit = 1;   -- 1 = apply, verify, ROLL BACK (default).  0 = apply, verify, COMMIT.

DECLARE @MigrationId    nvarchar(150) = N'20261224060103_AddCompanyDepartments';
DECLARE @Previous       nvarchar(150) = N'20261222085439_AddCampaignTracking';
DECLARE @ProductVersion nvarchar(32)  = N'10.0.16';
DECLARE @ExpectedServer sysname = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'] on [' + ISNULL(@ServerName, N'?') + N']; this script only runs against ['
             + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50500, @msg, 1;
END;

IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @Previous)
    THROW 50501, 'ABORTED: 20261222085439_AddCampaignTracking is not recorded; apply the earlier migrations first.', 1;
IF EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId > @MigrationId)
    THROW 50502, 'ABORTED: __EFMigrationsHistory contains a newer migration. Investigate manually.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) AND OBJECT_ID(N'dbo.CompanyDepartments') IS NOT NULL
    THROW 50503, 'ABORTED: dbo.CompanyDepartments already exists although the migration is not recorded. Not touched.', 1;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.CompanyDepartments', N'U') IS NULL
    BEGIN
        CREATE TABLE [CompanyDepartments] (
            [CompanyDepartmentId] int NOT NULL IDENTITY,
            [CampaignCompanyId] int NOT NULL,
            [DepartmentId] int NOT NULL,
            [RequiresTicketCompany] bit NOT NULL,
            CONSTRAINT [PK_CompanyDepartments] PRIMARY KEY ([CompanyDepartmentId]),
            CONSTRAINT [FK_CompanyDepartments_CampaignCompanies_CampaignCompanyId] FOREIGN KEY ([CampaignCompanyId]) REFERENCES [CampaignCompanies] ([CampaignCompanyId]) ON DELETE CASCADE,
            CONSTRAINT [FK_CompanyDepartments_Departments_DepartmentId] FOREIGN KEY ([DepartmentId]) REFERENCES [Departments] ([DepartmentId]) ON DELETE NO ACTION
        );
        EXEC sp_executesql N'CREATE UNIQUE INDEX [UX_CompanyDepartments_CompanyDepartment] ON [CompanyDepartments] ([CampaignCompanyId], [DepartmentId]);';
        EXEC sp_executesql N'CREATE UNIQUE INDEX [UX_CompanyDepartments_WholeDepartment] ON [CompanyDepartments] ([DepartmentId]) WHERE [RequiresTicketCompany] = 0;';
        EXEC sp_executesql N'
            INSERT INTO [CompanyDepartments] ([CampaignCompanyId], [DepartmentId], [RequiresTicketCompany])
            SELECT c.[CampaignCompanyId], d.[DepartmentId], m.[Shared]
            FROM (VALUES (1, N''CS'', 0), (1, N''COL'', 0), (1, N''REG'', 0), (1, N''HO'', 0), (1, N''CC'', 0), (1, N''ACC'', 0),
                         (2, N''FM'', 0), (3, N''LCS'', 1), (4, N''LCS'', 1)) AS m([TicketCompany], [Code], [Shared])
            INNER JOIN [CampaignCompanies] c ON c.[TicketCompany] = m.[TicketCompany]
            INNER JOIN [Departments] d ON UPPER(LTRIM(RTRIM(d.[Code]))) = m.[Code];';
    END;

    IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId)
        INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES (@MigrationId, @ProductVersion);

    -- Review these rows: every company and department the dashboard will show.
    EXEC sp_executesql N'
        SELECT c.[Name] AS Company, d.[Code], d.[Name] AS Department, u.[RequiresTicketCompany]
        FROM dbo.CompanyDepartments u
        JOIN dbo.CampaignCompanies c ON c.CampaignCompanyId = u.CampaignCompanyId
        JOIN dbo.Departments d ON d.DepartmentId = u.DepartmentId
        ORDER BY c.CampaignCompanyId, d.[Code];';

    IF (SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) <> 1
        THROW 50520, 'VALIDATION FAILED: migration not recorded exactly once.', 1;

    IF @DryRun = 1
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'DRY RUN SUCCESS - applied, verified and ROLLED BACK. Set @DryRun = 0 to commit.';
    END
    ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT 'COMMITTED. Migration 20261224060103_AddCompanyDepartments applied.';
    END;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'FAILED - transaction rolled back, nothing was changed.';
    THROW;
END CATCH;
