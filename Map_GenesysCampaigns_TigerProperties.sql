-- ############################################################################################
-- ## Data script: assign the 11 verified Genesys campaigns (6 Voice, 5 E-mail) to Tiger Properties.
-- ## NOT run automatically by anything, and NOT executed against Production.
-- ############################################################################################
-- Updates ONLY the 11 campaign ids you paste below, and ONLY those that have no company yet (an existing mapping is kept).
-- Emirate and Department are not touched. Campaigns discovered later are mapped on the Campaign Mapping page.
-- Needs: migration 20261222085439_AddCampaignTracking, and the campaigns already discovered (open Campaign Tracking once).
-- Unlike the page, this writes no audit entry and records no "mapped by" employee. The page's "Assign to ticked" does both.
--
-- HOW TO RUN (SSMS, one batch, no GO):
--   1. Set @ExpectedDatabase to the database you mean to change.
--   2. Run as is: with ids missing it changes nothing and lists the discovered campaigns. Paste the 11 ids.
--   3. Run with @Commit = 0 (applies, shows the result, ROLLS BACK). Check it, then set @Commit = 1 and run again.
-- ############################################################################################
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @ExpectedDatabase sysname = N'';   -- <- the database to change
DECLARE @Commit bit = 0;                   -- 0 = roll back (default), 1 = commit

DECLARE @Verified TABLE (GenesysCampaignId nvarchar(64) NOT NULL, Channel tinyint NOT NULL);   -- 1 = Voice, 2 = Email
INSERT INTO @Verified (GenesysCampaignId, Channel) VALUES
    (N'', 1), (N'', 1), (N'', 1), (N'', 1), (N'', 1), (N'', 1),   -- the 6 Voice campaign ids
    (N'', 2), (N'', 2), (N'', 2), (N'', 2), (N'', 2);             -- the 5 E-mail campaign ids

IF DB_NAME() <> @ExpectedDatabase
    THROW 50400, N'ABORTED: set @ExpectedDatabase to the database you are connected to. Nothing was changed.', 1;

IF EXISTS (SELECT 1 FROM @Verified WHERE LTRIM(RTRIM(GenesysCampaignId)) = N'')
BEGIN
    SELECT g.GenesysCampaignId, g.Name, CASE g.Channel WHEN 1 THEN N'Voice' WHEN 2 THEN N'Email' ELSE N'Other' END AS Channel,
           ISNULL(c.Name, N'Unassigned') AS Company
    FROM dbo.GenesysCampaigns g LEFT JOIN dbo.CampaignCompanies c ON c.CampaignCompanyId = g.CampaignCompanyId
    ORDER BY g.Channel, g.Name;
    PRINT N'Nothing was changed. Paste the 11 verified campaign ids into @Verified, using the list above.';
    RETURN;
END;

IF (SELECT COUNT(DISTINCT GenesysCampaignId) FROM @Verified) <> 11
    THROW 50401, N'ABORTED: the 11 ids must all be different. Nothing was changed.', 1;

IF EXISTS (SELECT 1 FROM @Verified v WHERE NOT EXISTS
          (SELECT 1 FROM dbo.GenesysCampaigns g WHERE g.GenesysCampaignId = v.GenesysCampaignId AND g.Channel = v.Channel))
BEGIN
    SELECT v.GenesysCampaignId AS NotFoundWithThatChannel, v.Channel FROM @Verified v WHERE NOT EXISTS
        (SELECT 1 FROM dbo.GenesysCampaigns g WHERE g.GenesysCampaignId = v.GenesysCampaignId AND g.Channel = v.Channel);
    THROW 50402, N'ABORTED: an id is unknown or in the wrong channel list. Nothing was changed.', 1;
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
    PRINT N'ROLLED BACK (dry run). Set @Commit = 1 to apply.';
END;
