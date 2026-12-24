BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261224060103_AddCompanyDepartments'
)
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
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261224060103_AddCompanyDepartments'
)
BEGIN
    CREATE UNIQUE INDEX [UX_CompanyDepartments_CompanyDepartment] ON [CompanyDepartments] ([CampaignCompanyId], [DepartmentId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261224060103_AddCompanyDepartments'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [UX_CompanyDepartments_WholeDepartment] ON [CompanyDepartments] ([DepartmentId]) WHERE [RequiresTicketCompany] = 0');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261224060103_AddCompanyDepartments'
)
BEGIN
    INSERT INTO [CompanyDepartments] ([CampaignCompanyId], [DepartmentId], [RequiresTicketCompany])
    SELECT c.[CampaignCompanyId], d.[DepartmentId], m.[Shared]
    FROM (VALUES (1, N'CS', 0), (1, N'COL', 0), (1, N'REG', 0), (1, N'HO', 0), (1, N'CC', 0), (1, N'ACC', 0),
                 (2, N'FM', 0), (3, N'LCS', 1), (4, N'LCS', 1)) AS m([TicketCompany], [Code], [Shared])
    INNER JOIN [CampaignCompanies] c ON c.[TicketCompany] = m.[TicketCompany]
    INNER JOIN [Departments] d ON UPPER(LTRIM(RTRIM(d.[Code]))) = m.[Code];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261224060103_AddCompanyDepartments'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261224060103_AddCompanyDepartments', N'10.0.16');
END;

COMMIT;
GO

