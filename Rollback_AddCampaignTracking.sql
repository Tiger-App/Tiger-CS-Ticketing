BEGIN TRANSACTION;
IF EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    DROP TABLE [CampaignCompanyAccess];
END;

IF EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    DROP TABLE [GenesysCampaigns];
END;

IF EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    DROP TABLE [CampaignCompanies];
END;

IF EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking'
)
BEGIN
    DELETE FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261222085439_AddCampaignTracking';
END;

COMMIT;
GO

