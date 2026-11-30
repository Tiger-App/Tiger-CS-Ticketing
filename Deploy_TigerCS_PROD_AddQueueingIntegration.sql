-- ############################################################################################
-- ## TigerCS PRODUCTION ONLY.
-- ## Server   : TGAESHJDBP02
-- ## Database : TigerCS_Ticketing_Prod   (any other server or database aborts before any change)
-- ## NOT EXECUTED by Claude. Review, then run yourself in SSMS (SQLCMD mode OFF).
-- ############################################################################################
-- Migration : 20261117101035_AddQueueingIntegration (EF Core 10.0.11)
--             The statements below are the EF-generated idempotent script AddQueueingIntegration.sql, unchanged, wrapped in a server/database
--             guard, one transaction, verification and a dry-run switch.
-- Depends on: 20261112071745_AddTicketAssignmentSupersededAt (must already be in __EFMigrationsHistory).
-- Effect    : adds 3 NULLABLE columns to dbo.Tickets (ExternalReference, ExternalTicketId, IntegrationSource), creates QueueingEvents, QueueingTicketLinks,
--             QueueingCompanyMappings, QueueingTicketTypeMappings, QueueingUserMappings with their indexes, records the migration. No existing row is changed.
-- Order     : run this BEFORE Deploy_TigerCS_PROD_AddQueueingTicketTypeName.sql (which needs QueueingTicketLinks).
-- Idempotent: if the migration is already recorded, nothing is changed. Tables present but migration NOT recorded (partial state) aborts untouched.
--
-- HOW TO RUN: 1. fresh full backup.  2. @DryRun = 1 (default): applies, verifies, ROLLS BACK.  3. read Messages ("DRY RUN SUCCESS").  4. @DryRun = 0 to COMMIT.
-- Run as ONE batch (no GO).
--
-- ROLLBACK (only after the new application build is stopped; data in these tables is lost): drop the five Queueing tables, then
--   ALTER TABLE dbo.Tickets DROP COLUMN ExternalReference, ExternalTicketId, IntegrationSource (drop any index/constraint on them first),
--   DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261117101035_AddQueueingIntegration';  -- restore from the backup if in doubt.
-- ############################################################################################

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;   -- required by the filtered unique index (SSMS default; sqlcmd defaults to OFF)
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @DryRun bit = 1;   -- 1 = apply, verify, ROLL BACK (default).  0 = apply, verify, COMMIT.

DECLARE @MigrationId nvarchar(150) = N'20261117101035_AddQueueingIntegration';
DECLARE @Previous    nvarchar(150) = N'20261112071745_AddTicketAssignmentSupersededAt';
DECLARE @ExpectedServer sysname = N'TGAESHJDBP02';
DECLARE @ExpectedDb     sysname = N'TigerCS_Ticketing_Prod';
DECLARE @msg nvarchar(2000);

DECLARE @ServerName sysname = CAST(@@SERVERNAME AS sysname);
IF DB_NAME() IS NULL OR DB_NAME() <> @ExpectedDb
   OR @ServerName IS NULL OR (UPPER(@ServerName) <> UPPER(@ExpectedServer) AND UPPER(@ServerName) NOT LIKE UPPER(@ExpectedServer) + N'\%')
BEGIN
    SET @msg = N'ABORTED: connected to database [' + ISNULL(DB_NAME(), N'?') + N'] on server [' + ISNULL(@ServerName, N'?')
             + N']; this Production script only runs against [' + @ExpectedDb + N'] on [' + @ExpectedServer + N']. Nothing was changed.';
    THROW 50400, @msg, 1;
END;
PRINT N'Guard passed. DryRun=' + CAST(@DryRun AS nvarchar(1));

IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
    THROW 50401, 'ABORTED: dbo.__EFMigrationsHistory is missing - wrong database?', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId)
   AND NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @Previous)
    THROW 50402, 'ABORTED: 20261112071745_AddTicketAssignmentSupersededAt is not recorded; apply the earlier migrations first.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId)
   AND (OBJECT_ID(N'dbo.QueueingEvents', N'U') IS NOT NULL OR OBJECT_ID(N'dbo.QueueingTicketLinks', N'U') IS NOT NULL
        OR OBJECT_ID(N'dbo.QueueingCompanyMappings', N'U') IS NOT NULL OR OBJECT_ID(N'dbo.QueueingTicketTypeMappings', N'U') IS NOT NULL
        OR OBJECT_ID(N'dbo.QueueingUserMappings', N'U') IS NOT NULL OR COL_LENGTH(N'dbo.Tickets', N'IntegrationSource') IS NOT NULL
        OR COL_LENGTH(N'dbo.Tickets', N'ExternalTicketId') IS NOT NULL OR COL_LENGTH(N'dbo.Tickets', N'ExternalReference') IS NOT NULL)
    THROW 50403, 'ABORTED: Queueing objects exist but the migration is not recorded (partial state). Investigate manually; nothing was changed.', 1;

DECLARE @TicketsBefore bigint = (SELECT COUNT_BIG(*) FROM dbo.Tickets);
DECLARE @WasRecorded bit = CASE WHEN EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) THEN 1 ELSE 0 END;

BEGIN TRY
    BEGIN TRANSACTION;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        ALTER TABLE [Tickets] ADD [ExternalReference] nvarchar(100) NULL;
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        ALTER TABLE [Tickets] ADD [ExternalTicketId] nvarchar(100) NULL;
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        ALTER TABLE [Tickets] ADD [IntegrationSource] nvarchar(50) NULL;
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE TABLE [QueueingCompanyMappings] (
            [QueueingCompanyMappingId] int NOT NULL IDENTITY,
            [CompanyId] nvarchar(100) NOT NULL,
            [DepartmentId] int NOT NULL,
            [IsActive] bit NOT NULL,
            [CreatedAtUtc] datetime2 NOT NULL,
            CONSTRAINT [PK_QueueingCompanyMappings] PRIMARY KEY ([QueueingCompanyMappingId]),
            CONSTRAINT [FK_QueueingCompanyMappings_Departments_DepartmentId] FOREIGN KEY ([DepartmentId]) REFERENCES [Departments] ([DepartmentId]) ON DELETE NO ACTION
        );
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE TABLE [QueueingEvents] (
            [QueueingEventId] bigint NOT NULL IDENTITY,
            [Source] nvarchar(50) NOT NULL,
            [EventId] nvarchar(100) NOT NULL,
            [EventType] tinyint NOT NULL,
            [ExternalTicketId] nvarchar(100) NOT NULL,
            [EventSequence] bigint NOT NULL,
            [OccurredAtUtc] datetime2 NOT NULL,
            [Payload] nvarchar(max) NULL,
            [PayloadHash] char(64) NOT NULL,
            [PayloadPurgedAtUtc] datetime2 NULL,
            [Status] tinyint NOT NULL,
            [OutcomeCode] nvarchar(64) NULL,
            [OutcomeDetail] nvarchar(1000) NULL,
            [TicketId] bigint NULL,
            [AttemptCount] int NOT NULL,
            [NextRetryAtUtc] datetime2 NULL,
            [ReceivedAtUtc] datetime2 NOT NULL,
            [ProcessedAtUtc] datetime2 NULL,
            CONSTRAINT [PK_QueueingEvents] PRIMARY KEY ([QueueingEventId])
        );
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE TABLE [QueueingTicketLinks] (
            [QueueingTicketLinkId] bigint NOT NULL IDENTITY,
            [TicketId] bigint NOT NULL,
            [ExternalTicketId] nvarchar(100) NOT NULL,
            [QueueNumber] nvarchar(100) NULL,
            [CompanyId] nvarchar(100) NULL,
            [ExternalTicketTypeId] nvarchar(100) NULL,
            [LastAppliedSequence] bigint NOT NULL,
            [LastAppliedOccurredAtUtc] datetime2 NOT NULL,
            [State] tinyint NOT NULL,
            [CounterId] nvarchar(100) NULL,
            [AssignedExternalUserId] nvarchar(100) NULL,
            [CreatedAtUtc] datetime2 NOT NULL,
            [RowVersion] rowversion NOT NULL,
            CONSTRAINT [PK_QueueingTicketLinks] PRIMARY KEY ([QueueingTicketLinkId]),
            CONSTRAINT [FK_QueueingTicketLinks_Tickets_TicketId] FOREIGN KEY ([TicketId]) REFERENCES [Tickets] ([TicketId]) ON DELETE NO ACTION
        );
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE TABLE [QueueingTicketTypeMappings] (
            [QueueingTicketTypeMappingId] int NOT NULL IDENTITY,
            [CompanyId] nvarchar(100) NOT NULL,
            [TicketTypeId] nvarchar(100) NOT NULL,
            [RequestTypeId] int NOT NULL,
            [IsActive] bit NOT NULL,
            [CreatedAtUtc] datetime2 NOT NULL,
            CONSTRAINT [PK_QueueingTicketTypeMappings] PRIMARY KEY ([QueueingTicketTypeMappingId])
        );
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE TABLE [QueueingUserMappings] (
            [QueueingUserMappingId] int NOT NULL IDENTITY,
            [ExternalUserId] nvarchar(100) NOT NULL,
            [EmployeeId] uniqueidentifier NOT NULL,
            [IsActive] bit NOT NULL,
            [CreatedAtUtc] datetime2 NOT NULL,
            CONSTRAINT [PK_QueueingUserMappings] PRIMARY KEY ([QueueingUserMappingId])
        );
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        EXEC(N'CREATE UNIQUE INDEX [UX_Tickets_IntegrationSource_ExternalTicketId] ON [Tickets] ([IntegrationSource], [ExternalTicketId]) WHERE [IntegrationSource] IS NOT NULL AND [ExternalTicketId] IS NOT NULL');
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE INDEX [IX_QueueingCompanyMappings_DepartmentId] ON [QueueingCompanyMappings] ([DepartmentId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingCompanyMappings_CompanyId] ON [QueueingCompanyMappings] ([CompanyId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        EXEC(N'CREATE INDEX [IX_QueueingEvents_PurgeablePayloads] ON [QueueingEvents] ([ProcessedAtUtc]) WHERE [Payload] IS NOT NULL AND [Status] = 2');
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE INDEX [IX_QueueingEvents_Status_NextRetry] ON [QueueingEvents] ([Status], [NextRetryAtUtc]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE INDEX [IX_QueueingEvents_Ticket_Sequence] ON [QueueingEvents] ([Source], [ExternalTicketId], [EventSequence]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingEvents_Source_EventId] ON [QueueingEvents] ([Source], [EventId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingTicketLinks_ExternalTicketId] ON [QueueingTicketLinks] ([ExternalTicketId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingTicketLinks_TicketId] ON [QueueingTicketLinks] ([TicketId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingTicketTypeMappings_Company_Type] ON [QueueingTicketTypeMappings] ([CompanyId], [TicketTypeId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingUserMappings_EmployeeId] ON [QueueingUserMappings] ([EmployeeId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        CREATE UNIQUE INDEX [UX_QueueingUserMappings_ExternalUserId] ON [QueueingUserMappings] ([ExternalUserId]);
    END;

    IF NOT EXISTS (
        SELECT * FROM [__EFMigrationsHistory]
        WHERE [MigrationId] = N'20261117101035_AddQueueingIntegration'
    )
    BEGIN
        INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
        VALUES (N'20261117101035_AddQueueingIntegration', N'10.0.11');
    END;

    IF (SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = @MigrationId) <> 1
        THROW 50420, 'VALIDATION FAILED: migration not recorded exactly once.', 1;
    IF (SELECT COUNT_BIG(*) FROM dbo.Tickets) <> @TicketsBefore
        THROW 50421, 'VALIDATION FAILED: Tickets row count changed.', 1;
    IF OBJECT_ID(N'dbo.QueueingEvents', N'U') IS NULL OR OBJECT_ID(N'dbo.QueueingTicketLinks', N'U') IS NULL OR OBJECT_ID(N'dbo.QueueingCompanyMappings', N'U') IS NULL
       OR OBJECT_ID(N'dbo.QueueingTicketTypeMappings', N'U') IS NULL OR OBJECT_ID(N'dbo.QueueingUserMappings', N'U') IS NULL
       OR COL_LENGTH(N'dbo.Tickets', N'IntegrationSource') IS NULL OR COL_LENGTH(N'dbo.Tickets', N'ExternalTicketId') IS NULL OR COL_LENGTH(N'dbo.Tickets', N'ExternalReference') IS NULL
        THROW 50422, 'VALIDATION FAILED: expected Queueing tables / Tickets columns are missing.', 1;

    IF @DryRun = 1
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'DRY RUN SUCCESS - everything applied and verified inside a transaction that was ROLLED BACK. Nothing was changed. Set @DryRun = 0 to commit.';
    END
    ELSE
    BEGIN
        COMMIT TRANSACTION;
        PRINT 'COMMITTED. Migration 20261117101035_AddQueueingIntegration applied.';
    END;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'FAILED - transaction rolled back, nothing was changed.';
    THROW;
END CATCH;
