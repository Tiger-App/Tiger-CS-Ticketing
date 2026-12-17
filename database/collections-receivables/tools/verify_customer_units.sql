/* Read-only. After the first Customer Units load: confirms the snapshot holds every status and the acceptance case (Lead 307307, Lily Tower 136, unit 2219). */
SET NOCOUNT ON;
SELECT 'state' AS section, Loaded = CASE WHEN CurrentRunId IS NULL THEN 0 ELSE 1 END, LastSuccessUtc, LastAttemptStatus, LastError, RowCount_, LastNote FROM dbo.CustomerUnitsState WHERE Id = 1;
DECLARE @run uniqueidentifier = (SELECT CurrentRunId FROM dbo.CustomerUnitsState WHERE Id = 1);
SELECT 'by_status' AS section, LeadStatus, StatusName, COUNT(*) AS Relations FROM dbo.CustomerUnitRelation WHERE RunId = @run GROUP BY LeadStatus, StatusName ORDER BY LeadStatus;
SELECT 'lead_307307' AS section, LeadId, LeadStatus, StatusName, CrmCustomerId, FullName, PhoneNorm, ProjectId, ProjectCode, ProjectName, CrmUnitId, UnitNumber, UnitCode
  FROM dbo.CustomerUnitRelation WHERE RunId = @run AND LeadId = 307307;
SELECT 'lily_tower_2219' AS section, LeadId, LeadStatus, StatusName, CrmCustomerId, FullName, UnitNumber, UnitCode
  FROM dbo.CustomerUnitRelation WHERE RunId = @run AND ProjectId = 136 AND UnitNumber = N'2219';
-- Collections must be unaffected: its snapshot still holds Sold / Contract only.
SELECT 'collections_owner_statuses' AS section, o.LeadStatus, COUNT(*) AS Owners
  FROM dbo.CollectionsCrmOwnerState s JOIN dbo.CollectionsCrmUnitOwner o ON o.RunId = s.CurrentRunId WHERE s.Id = 1 GROUP BY o.LeadStatus ORDER BY o.LeadStatus;
