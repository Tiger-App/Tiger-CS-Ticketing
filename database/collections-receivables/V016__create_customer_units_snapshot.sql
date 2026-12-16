/*
  V016 - Customer Units snapshot: every CRM customer-unit relationship of EVERY lead status (Approved, Cancelled, Sold, Contract, ...), for the Customer Units page.

  Independent of Collections: dbo.CollectionsCrmUnitOwner / usp_Collections_*CrmUnitOwners (V010 / V012) and their Sold / Contract eligibility are NOT touched. The application loads
  GET /TicketingSystem/GetUnitOwners?includeAllStatuses=true (docs/Customer-Units-CRM-Change-Request.md) into its own tables and publishes a complete run atomically; a failed or empty load
  never replaces the data.

  Objects
    dbo.CustomerUnitsState       table   one row: current run, last attempt / success, counts, note
    dbo.CustomerUnitRelation     table   one row per (lead, customer, unit) of a run: the CRM status id AND name exactly as CRM sent them
    dbo.usp_CustomerUnits_Store / _Publish / _RecordFailure / _GetState
  Idempotent (IF NOT EXISTS / CREATE OR ALTER). Needs V010 (dbo.fn_CollectionsUnitKey is used by the page's unit filter). Additive only: no existing object is changed.
  Rollback: DROP the four procedures, then dbo.CustomerUnitRelation, then dbo.CustomerUnitsState.
*/
IF OBJECT_ID(N'dbo.CustomerUnitsState', N'U') IS NULL
CREATE TABLE dbo.CustomerUnitsState
(
    Id                tinyint          NOT NULL CONSTRAINT PK_CustomerUnitsState PRIMARY KEY CONSTRAINT CK_CustomerUnitsState_Id CHECK (Id = 1),
    CurrentRunId      uniqueidentifier NULL,
    LastSuccessUtc    datetime2(3)     NULL,
    LastAttemptUtc    datetime2(3)     NULL,
    LastAttemptStatus varchar(20)      NULL,
    LastError         nvarchar(1000)   NULL,
    RowCount_         int              NOT NULL CONSTRAINT DF_CustomerUnitsState_Rows DEFAULT (0),
    LastNote          nvarchar(1000)   NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.CustomerUnitsState WHERE Id = 1) INSERT dbo.CustomerUnitsState (Id) VALUES (1);
GO
IF OBJECT_ID(N'dbo.CustomerUnitRelation', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CustomerUnitRelation
    (
        RunId         uniqueidentifier NOT NULL,
        RelationSeq   int IDENTITY(1,1) NOT NULL,
        LeadId        int            NOT NULL,
        LeadStatus    int            NOT NULL,      -- CRM's status id, as sent
        StatusName    nvarchar(200)  NOT NULL,      -- CRM's status name, as sent ('' when CRM sent none)
        CrmCustomerId int            NOT NULL,
        FullName      nvarchar(400)  NOT NULL,
        Mobile        nvarchar(100)  NOT NULL,
        PhoneNorm     nvarchar(50)   NOT NULL,      -- E.164 by the application's normaliser; '' = missing or invalid
        ProjectId     int            NOT NULL,
        ProjectCode   nvarchar(50)   NOT NULL,
        ProjectName   nvarchar(400)  NOT NULL,
        CrmUnitId     int            NOT NULL,
        UnitNumber    nvarchar(100)  NOT NULL,
        UnitCode      nvarchar(220) COLLATE Latin1_General_BIN2 NOT NULL,   -- 'TP136-2219', '' when CRM sent no project code
        CONSTRAINT PK_CustomerUnitRelation PRIMARY KEY CLUSTERED (RunId, RelationSeq)
    );
    CREATE INDEX IX_CustomerUnitRelation_Customer ON dbo.CustomerUnitRelation (RunId, CrmCustomerId);
    CREATE INDEX IX_CustomerUnitRelation_Project ON dbo.CustomerUnitRelation (RunId, ProjectId, LeadStatus);
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_CustomerUnits_Store @RunId uniqueidentifier, @Json nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.CustomerUnitRelation (RunId, LeadId, LeadStatus, StatusName, CrmCustomerId, FullName, Mobile, PhoneNorm, ProjectId, ProjectCode, ProjectName, CrmUnitId, UnitNumber, UnitCode)
    SELECT @RunId, j.LeadId, j.LeadStatus, ISNULL(j.StatusName, N''), j.CustomerId, ISNULL(j.FullName, N''), ISNULL(j.Mobile, N''), ISNULL(j.PhoneNorm, N''),
           j.ProjectId, ISNULL(j.ProjectCode, N''), ISNULL(j.ProjectName, N''), j.UnitId, j.UnitNumber, ISNULL(j.UnitCode, N'')
      FROM OPENJSON(@Json) WITH (LeadId int '$.leadId', LeadStatus int '$.leadStatus', StatusName nvarchar(200) '$.statusName', CustomerId int '$.customerId', FullName nvarchar(400) '$.fullName',
                                 Mobile nvarchar(100) '$.mobile', PhoneNorm nvarchar(50) '$.phoneNorm', ProjectId int '$.projectId', ProjectCode nvarchar(50) '$.projectCode',
                                 ProjectName nvarchar(400) '$.projectName', UnitId int '$.unitId', UnitNumber nvarchar(100) '$.unitNumber', UnitCode nvarchar(220) '$.unitCode') j;
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_CustomerUnits_Publish @RunId uniqueidentifier, @ExpectedRows int, @Note nvarchar(1000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n int = (SELECT COUNT(*) FROM dbo.CustomerUnitRelation WHERE RunId = @RunId);
    IF @n = 0 OR @n <> @ExpectedRows
    BEGIN
        DELETE FROM dbo.CustomerUnitRelation WHERE RunId = @RunId;
        THROW 50041, N'The staged Customer Units rows do not match the expected row count; nothing was published.', 1;
    END;
    DECLARE @now datetime2(3) = SYSUTCDATETIME();
    BEGIN TRANSACTION;
        UPDATE dbo.CustomerUnitsState
           SET CurrentRunId = @RunId, LastSuccessUtc = @now, LastAttemptUtc = @now, LastAttemptStatus = 'Succeeded', LastError = NULL, RowCount_ = @n, LastNote = LEFT(@Note, 1000)
         WHERE Id = 1;
    COMMIT;
    DELETE FROM dbo.CustomerUnitRelation WHERE RunId <> @RunId;
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_CustomerUnits_RecordFailure @Message nvarchar(1000)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.CustomerUnitsState SET LastAttemptUtc = SYSUTCDATETIME(), LastAttemptStatus = 'Failed', LastError = LEFT(@Message, 1000) WHERE Id = 1;
    DELETE FROM dbo.CustomerUnitRelation WHERE RunId <> ISNULL((SELECT CurrentRunId FROM dbo.CustomerUnitsState WHERE Id = 1), '00000000-0000-0000-0000-000000000000');
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_CustomerUnits_GetState
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(CASE WHEN CurrentRunId IS NULL THEN 0 ELSE 1 END AS bit) AS Loaded, LastSuccessUtc, LastAttemptUtc, LastAttemptStatus, LastError, RowCount_ AS TotalRows, LastNote
      FROM dbo.CustomerUnitsState WHERE Id = 1;
END;
GO
