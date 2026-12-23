-- ############################################################################################
-- ## Data script: assign the 11 verified Genesys campaigns (6 Voice, 5 E-mail) to Tiger Properties.
-- ## NOT run automatically by anything, and NOT executed against Production.
-- ############################################################################################
-- Updates ONLY the 11 verified campaign ids listed below, and ONLY those that have no company yet (an existing mapping is kept).
-- Emirate and Department are not touched. Campaigns discovered later are mapped on the Campaign Mapping page.
-- Needs: migration 20261222085439_AddCampaignTracking, and the campaigns already discovered (open Campaign Tracking once).
-- Unlike the page, this writes no audit entry and records no "mapped by" employee. The page's "Assign to ticked" does both.
--
-- HOW TO RUN (SSMS, one batch, no GO):
--   1. Connect to the database and run as is: a DRY RUN. It applies, shows the 11 campaigns, and ROLLS BACK.
--   2. Check the output, then set @Commit = 1 and @ExpectedDatabase to that database's name, and run again.
-- ############################################################################################
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Commit bit = 0;                   -- 0 = dry run: roll back (default). 1 = commit.
DECLARE @ExpectedDatabase sysname = N'';   -- required only to commit: the database you mean to change

DECLARE @Verified TABLE (GenesysCampaignId nvarchar(64) NOT NULL, Channel tinyint NOT NULL);   -- 1 = Voice, 2 = Email
INSERT INTO @Verified (GenesysCampaignId, Channel) VALUES
    (N'5855c331-de3d-4cf5-9d38-21d820e2ac3a', 1),
    (N'f09dc261-3fd7-43c0-8e52-50b6ba4477b1', 1),
    (N'34763576-2a34-45e5-a9e3-9f8d0c65d79f', 1),
    (N'b17175b4-b59b-482e-a91b-d235c608442c', 1),
    (N'41a25df9-8eec-457e-a3f5-b3316c2858ac', 1),
    (N'45c9260e-c863-4885-b06b-c56dbd890810', 1),
    (N'41679991-f02b-4b58-88ed-eae94c2d001a', 2),
    (N'fe05eb91-7e22-4acd-a06d-b0ffb868f872', 2),
    (N'b9a46dd7-42b6-45fd-89f3-6cef01bb9de7', 2),
    (N'3811f43c-72d4-411f-bdb7-35a357d1d802', 2),
    (N'24017e91-5f4e-42e5-8762-67671dd548e9', 2);

PRINT CONCAT(N'Database: ', DB_NAME(), N'   Mode: ', CASE WHEN @Commit = 1 THEN N'COMMIT' ELSE N'DRY RUN' END);
IF @Commit = 1 AND DB_NAME() <> @ExpectedDatabase
    THROW 50400, N'ABORTED: to commit, set @ExpectedDatabase to the database you are connected to. Nothing was changed.', 1;

IF (SELECT COUNT(DISTINCT GenesysCampaignId) FROM @Verified) <> 11
    THROW 50401, N'ABORTED: the 11 ids must all be different. Nothing was changed.', 1;

IF EXISTS (SELECT 1 FROM @Verified v WHERE NOT EXISTS
          (SELECT 1 FROM dbo.GenesysCampaigns g WHERE g.GenesysCampaignId = v.GenesysCampaignId AND g.Channel = v.Channel))
BEGIN
    SELECT v.GenesysCampaignId AS NotFoundWithThatChannel, v.Channel FROM @Verified v WHERE NOT EXISTS
        (SELECT 1 FROM dbo.GenesysCampaigns g WHERE g.GenesysCampaignId = v.GenesysCampaignId AND g.Channel = v.Channel);
    THROW 50402, N'ABORTED: an id above is not in this database yet (open Campaign Tracking once) or has another channel. Nothing was changed.', 1;
END;

DECLARE @CompanyId int = (SELECT CampaignCompanyId FROM dbo.CampaignCompanies WHERE Name = N'Tiger Properties' AND IsActive = 1);
IF @CompanyId IS NULL
    THROW 50403, N'ABORTED: there is no active campaign company named Tiger Properties. Nothing was changed.', 1;

BEGIN TRANSACTION;

UPDATE g SET g.CampaignCompanyId = @CompanyId, g.MappedAtUtc = SYSUTCDATETIME()
FROM dbo.GenesysCampaigns g INNER JOIN @Verified v ON v.GenesysCampaignId = g.GenesysCampaignId
WHERE g.CampaignCompanyId IS NULL;
PRINT CONCAT(N'Assigned to Tiger Properties: ', @@ROWCOUNT);

-- All 11 as they now stand. Any company other than Tiger Properties was mapped before and has been left alone.
SELECT g.GenesysCampaignId, g.Name, g.Channel, c.Name AS Company, g.Emirate, g.DepartmentId
FROM dbo.GenesysCampaigns g
INNER JOIN @Verified v ON v.GenesysCampaignId = g.GenesysCampaignId
LEFT JOIN dbo.CampaignCompanies c ON c.CampaignCompanyId = g.CampaignCompanyId
ORDER BY g.Channel, g.Name;

IF @Commit = 1
BEGIN
    COMMIT TRANSACTION;
    PRINT N'COMMITTED.';
END
ELSE
BEGIN
    ROLLBACK TRANSACTION;
    PRINT N'ROLLED BACK (dry run). Nothing was changed.';
END;
