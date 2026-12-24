-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY.
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any change)
-- ## NOT EXECUTED by Claude against any real database. Review, then run yourself in SSMS (SQLCMD mode OFF).
-- ############################################################################################
-- Purpose   : creates the Customer Services departments of Hirmas (Dubai, HCS) and Sabeel (Sharjah, SCS).
-- Depends on: Deploy_TigerCS_PROD_AddCompanyDepartments.sql (migration 20261224060103_AddCompanyDepartments). Not an EF migration itself.
-- Creates   : for each of the two: the department, its CompanyDepartments row, and the same default classification every department except
--             Collections has (General category, General request type, its own published <CODE>-GENERAL-001 workflow). Without that default
--             nobody can create a ticket in the department.
-- Creates NOT: no user membership, no role or permission, no Genesys or Queueing mapping, no assignment rule, no SLA row, no company access.
-- Changes   : NO existing row. No ticket, department, assignment or configuration is updated or deleted.
-- ORDER     : deploy the new Api/Web build FIRST (older builds do not set the company of an HCS/SCS ticket), then run this script.
-- HOW TO RUN: confirm a fresh backup; leave @DryRun = 1 and expect "DRY RUN SUCCESS" and the listed rows; set @DryRun = 0 to commit.
-- ROLLBACK  : deactivate the two departments (Administration > Departments). Delete rows only while no ticket or user refers to them.
-- ############################################################################################

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @DryRun bit = 1;   -- 1 = apply, verify, ROLL BACK (default).  0 = apply, verify, COMMIT.

DECLARE @ExpectedServer sysname = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: connected to [' + ISNULL(DB_NAME(), N'?') + N'] on [' + ISNULL(@ServerName, N'?') + N']; this script only runs against ['
             + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50600, @msg, 1;
END;

IF OBJECT_ID(N'dbo.CompanyDepartments', N'U') IS NULL
    THROW 50601, 'ABORTED: dbo.CompanyDepartments does not exist; run Deploy_TigerCS_PROD_AddCompanyDepartments.sql first.', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.Priorities WHERE PriorityId = 3)
    THROW 50606, 'ABORTED: priority 3 (Medium) does not exist; the default request type needs it.', 1;

DECLARE @New TABLE (Code nvarchar(50) NOT NULL, Name nvarchar(200) NOT NULL, TicketCompany tinyint NOT NULL);
INSERT INTO @New (Code, Name, TicketCompany) VALUES (N'HCS', N'Hirmas Customer Services', 4), (N'SCS', N'Sabeel Customer Services', 3);

IF (SELECT COUNT(*) FROM @New n JOIN dbo.CampaignCompanies c ON c.TicketCompany = n.TicketCompany AND c.IsActive = 1) <> 2
    THROW 50602, 'ABORTED: the active Hirmas and Sabeel companies were not found in CampaignCompanies.', 1;
-- A department that only half matches is somebody else's: never adopted or renamed.
IF EXISTS (SELECT 1 FROM dbo.Departments d JOIN @New n ON d.Code = n.Code OR d.Name = n.Name WHERE d.Code <> n.Code OR d.Name <> n.Name)
    THROW 50603, 'ABORTED: a department already uses one of these codes or names differently. Nothing was changed.', 1;

BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @Now datetime2 = SYSUTCDATETIME();
    DECLARE @Code nvarchar(50), @Name nvarchar(200), @TicketCompany tinyint;
    DECLARE @DepartmentId int, @CompanyId int, @WorkflowId int, @TemplateId int, @WorkflowCode nvarchar(50), @WorkflowName nvarchar(200), @Description nvarchar(1000);

    DECLARE new_departments CURSOR LOCAL FAST_FORWARD FOR SELECT Code, Name, TicketCompany FROM @New ORDER BY Code;
    OPEN new_departments;
    FETCH NEXT FROM new_departments INTO @Code, @Name, @TicketCompany;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SELECT @CompanyId = CampaignCompanyId FROM dbo.CampaignCompanies WHERE TicketCompany = @TicketCompany AND IsActive = 1;

        IF NOT EXISTS (SELECT 1 FROM dbo.Departments WHERE Code = @Code)
            INSERT INTO dbo.Departments (Name, Code, IsActive) VALUES (@Name, @Code, 1);
        SELECT @DepartmentId = DepartmentId FROM dbo.Departments WHERE Code = @Code;

        IF EXISTS (SELECT 1 FROM dbo.CompanyDepartments WHERE DepartmentId = @DepartmentId AND (CampaignCompanyId <> @CompanyId OR RequiresTicketCompany = 1))
            THROW 50604, 'ABORTED: the department is already configured for another company. Nothing was changed.', 1;
        IF NOT EXISTS (SELECT 1 FROM dbo.CompanyDepartments WHERE DepartmentId = @DepartmentId AND CampaignCompanyId = @CompanyId)
            INSERT INTO dbo.CompanyDepartments (CampaignCompanyId, DepartmentId, RequiresTicketCompany) VALUES (@CompanyId, @DepartmentId, 0);

        IF NOT EXISTS (SELECT 1 FROM dbo.RequestTypes WHERE DepartmentId = @DepartmentId AND Name = N'General')
        BEGIN
            SET @WorkflowCode = @Code + N'-GENERAL-001';
            IF EXISTS (SELECT 1 FROM dbo.Workflows WHERE Code = @WorkflowCode) OR EXISTS (SELECT 1 FROM dbo.WorkflowTemplates WHERE Code = @WorkflowCode)
                THROW 50605, 'ABORTED: the default workflow code of a new department is already in use. Nothing was changed.', 1;
            SET @WorkflowName = @WorkflowCode + N' General';
            SET @Description = LEFT(N'Default classification: ' + @Name + N' / General. ' + @Code + N' Queue -> Agent -> Review -> Resolve -> Close. Used when a ticket has no valid classification.', 500);

            INSERT INTO dbo.Workflows (Code, Name, Description, IsActive, CreatedAtUtc) VALUES (@WorkflowCode, @WorkflowName, @Description, 1, @Now);
            SET @WorkflowId = CAST(SCOPE_IDENTITY() AS int);
            INSERT INTO dbo.WorkflowTemplates
                (Code, Name, Description, AllowsPendingCustomer, AllowsPendingInternal, RequiresApproval, IsActive,
                 WorkflowId, VersionNumber, Status, CreatedAtUtc, CreatedByEmployeeId, PublishedAtUtc, PublishedByEmployeeId)
            VALUES (@WorkflowCode, @WorkflowName, @Description, 0, 0, 0, 1, @WorkflowId, 1, 2, @Now, NULL, @Now, NULL);
            SET @TemplateId = CAST(SCOPE_IDENTITY() AS int);
            INSERT INTO dbo.WorkflowTemplateSteps (WorkflowTemplateId, Sequence, Name, Kind, IsOptional, ApprovalType)
            SELECT @TemplateId, v.Sequence, v.Name, v.Kind, 0, NULL
            FROM (VALUES (1, N'Ticket Created', 1), (2, @Code + N' Queue', 2), (3, N'Agent', 2), (4, N'Review', 5), (5, N'Resolve', 8), (6, N'Close', 9))
                 AS v(Sequence, Name, Kind);
            INSERT INTO dbo.RequestTypes
                (DepartmentId, Name, WorkflowId, DefaultPriorityId, AllowAgentPriorityChange, AllowPendingCustomer, AllowPendingInternal, AllowReopen, RequiredFieldsJson, IsActive)
            VALUES (@DepartmentId, N'General', @WorkflowId, 3, 0, 1, 1, 1, NULL, 1);
        END;

        IF NOT EXISTS (SELECT 1 FROM dbo.Categories WHERE DepartmentId = @DepartmentId AND Name = N'General')
            INSERT INTO dbo.Categories (Name, DepartmentId, ParentCategoryId, IsActive) VALUES (N'General', @DepartmentId, NULL, 1);

        FETCH NEXT FROM new_departments INTO @Code, @Name, @TicketCompany;
    END;
    CLOSE new_departments; DEALLOCATE new_departments;

    -- Review these rows: the two departments, their company, and what was set up for them.
    SELECT c.Name AS Company, d.Code, d.Name AS Department,
           (SELECT COUNT(*) FROM dbo.Categories x WHERE x.DepartmentId = d.DepartmentId) AS Categories,
           (SELECT COUNT(*) FROM dbo.RequestTypes x WHERE x.DepartmentId = d.DepartmentId) AS RequestTypes,
           (SELECT COUNT(*) FROM dbo.UserDepartmentAssignments x WHERE x.DepartmentId = d.DepartmentId) AS Members
    FROM @New n
    JOIN dbo.Departments d ON d.Code = n.Code
    JOIN dbo.CompanyDepartments u ON u.DepartmentId = d.DepartmentId
    JOIN dbo.CampaignCompanies c ON c.CampaignCompanyId = u.CampaignCompanyId
    ORDER BY d.Code;

    IF (SELECT COUNT(*) FROM @New n JOIN dbo.Departments d ON d.Code = n.Code JOIN dbo.CompanyDepartments u ON u.DepartmentId = d.DepartmentId) <> 2
        THROW 50620, 'VALIDATION FAILED: expected exactly one company per new department.', 1;

    IF @DryRun = 1
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'DRY RUN SUCCESS - applied, verified and ROLLED BACK. Set @DryRun = 0 to commit.';
    END
    ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT 'COMMITTED. Hirmas and Sabeel Customer Services created.';
    END;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'FAILED - transaction rolled back, nothing was changed.';
    THROW;
END CATCH;
