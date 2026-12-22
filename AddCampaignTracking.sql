BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE TABLE [CampaignCompanies] (
        [CampaignCompanyId] int NOT NULL IDENTITY,
        [Name] nvarchar(100) NOT NULL,
        [TicketCompany] tinyint NULL,
        [IsActive] bit NOT NULL,
        CONSTRAINT [PK_CampaignCompanies] PRIMARY KEY ([CampaignCompanyId])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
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
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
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
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    IF EXISTS (SELECT * FROM [sys].[identity_columns] WHERE [name] IN (N'CampaignCompanyId', N'IsActive', N'Name', N'TicketCompany') AND [object_id] = OBJECT_ID(N'[CampaignCompanies]'))
        SET IDENTITY_INSERT [CampaignCompanies] ON;
    EXEC(N'INSERT INTO [CampaignCompanies] ([CampaignCompanyId], [IsActive], [Name], [TicketCompany])
    VALUES (1, CAST(1 AS bit), N''Tiger Properties'', CAST(1 AS tinyint)),
    (2, CAST(1 AS bit), N''Tasleeh'', CAST(2 AS tinyint)),
    (3, CAST(1 AS bit), N''Sabeel'', CAST(3 AS tinyint)),
    (4, CAST(1 AS bit), N''Hirmas'', CAST(4 AS tinyint)),
    (5, CAST(1 AS bit), N''Holiday Homes'', NULL),
    (6, CAST(1 AS bit), N''Samaya'', NULL)');
    IF EXISTS (SELECT * FROM [sys].[identity_columns] WHERE [name] IN (N'CampaignCompanyId', N'IsActive', N'Name', N'TicketCompany') AND [object_id] = OBJECT_ID(N'[CampaignCompanies]'))
        SET IDENTITY_INSERT [CampaignCompanies] OFF;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE UNIQUE INDEX [IX_CampaignCompanies_Name] ON [CampaignCompanies] ([Name]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE INDEX [IX_CampaignCompanyAccess_CampaignCompanyId] ON [CampaignCompanyAccess] ([CampaignCompanyId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE UNIQUE INDEX [IX_CampaignCompanyAccess_EmployeeId_CampaignCompanyId] ON [CampaignCompanyAccess] ([EmployeeId], [CampaignCompanyId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE INDEX [IX_GenesysCampaigns_CampaignCompanyId] ON [GenesysCampaigns] ([CampaignCompanyId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE INDEX [IX_GenesysCampaigns_DepartmentId] ON [GenesysCampaigns] ([DepartmentId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    CREATE UNIQUE INDEX [IX_GenesysCampaigns_GenesysCampaignId] ON [GenesysCampaigns] ([GenesysCampaignId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261222085439_AddCampaignTracking', N'10.0.11');
END;

COMMIT;
GO

