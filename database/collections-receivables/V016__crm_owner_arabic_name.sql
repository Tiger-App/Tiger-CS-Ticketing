/*
  V016 - CRM owners: keep the customer's Arabic name.

  Why: GetUnitOwners sends FullNameArabic, but the snapshot kept only one name (English, else Arabic), so Customer Details -> Contact Info could never show "Full Name Arabic" for a
  customer that has no ticket. E-mail (Email / EmailNorm) is already stored by V010 and needs no change.

  What this does (idempotent, no data is invented or deleted):
    1. dbo.CollectionsCrmUnitOwner gains FullNameArabic (empty = CRM sent none; rows of runs stored before this script stay empty until the next CRM refresh).
    2. usp_Collections_StoreCrmUnitOwners also stores $.fullNameArabic. It is otherwise identical to the V012 version.
  Order: after V012 (the procedure it replaces) and before the next CRM owner refresh.
*/
SET NOCOUNT ON;
GO

IF COL_LENGTH(N'dbo.CollectionsCrmUnitOwner', N'FullNameArabic') IS NULL
    ALTER TABLE dbo.CollectionsCrmUnitOwner ADD FullNameArabic nvarchar(400) NOT NULL CONSTRAINT DF_CollectionsCrmUnitOwner_FullNameArabic DEFAULT (N'');
GO

CREATE OR ALTER PROCEDURE dbo.usp_Collections_StoreCrmUnitOwners @RunId uniqueidentifier, @Json nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.CollectionsCrmUnitOwner (RunId, UnitKey, ProjectCode, UnitNumber, LeadId, LeadStatus, CrmCustomerId, CrmUnitId, ProjectId, FullName, Mobile, Email, PhoneNorm, EmailNorm, ProjectName, FullNameArabic)
    SELECT @RunId, j.UnitKey, j.ProjectCode, j.UnitNumber, j.LeadId, j.LeadStatus, j.CustomerId, j.UnitId, j.ProjectId, ISNULL(j.FullName, N''), ISNULL(j.Mobile, N''), ISNULL(j.Email, N''),
           ISNULL(j.PhoneNorm, N''), ISNULL(j.EmailNorm, N''), ISNULL(LTRIM(RTRIM(j.ProjectName)), N''), ISNULL(LTRIM(RTRIM(j.FullNameArabic)), N'')
      FROM OPENJSON(@Json) WITH (UnitKey nvarchar(220) '$.unitKey', ProjectCode nvarchar(50) '$.projectCode', UnitNumber nvarchar(100) '$.unitNumber', LeadId int '$.leadId',
                                 LeadStatus int '$.leadStatus', CustomerId int '$.customerId', UnitId int '$.unitId', ProjectId int '$.projectId', FullName nvarchar(400) '$.fullName',
                                 Mobile nvarchar(100) '$.mobile', Email nvarchar(320) '$.email', PhoneNorm nvarchar(50) '$.phoneNorm', EmailNorm nvarchar(320) '$.emailNorm',
                                 ProjectName nvarchar(400) '$.projectName', FullNameArabic nvarchar(400) '$.fullNameArabic') j;
END;
GO
