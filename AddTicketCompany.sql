BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261201130902_AddTicketCompany'
)
BEGIN
    ALTER TABLE [Tickets] ADD [Company] tinyint NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261201130902_AddTicketCompany'
)
BEGIN
    CREATE INDEX [IX_Tickets_Company] ON [Tickets] ([Company]);
END;

-- Historical backfill by ORIGINATING department code only (CS, COL -> Tiger Properties = 1; FM -> Tasleeh = 2). Leasing (LCS) stays NULL = Unclassified.
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261201130902_AddTicketCompany'
)
BEGIN
    EXEC(N'
UPDATE t SET t.Company = CASE UPPER(LTRIM(RTRIM(d.Code))) WHEN ''CS'' THEN 1 WHEN ''COL'' THEN 1 WHEN ''FM'' THEN 2 END
FROM Tickets t
INNER JOIN Departments d ON d.DepartmentId = t.OriginatingDepartmentId
WHERE t.Company IS NULL AND UPPER(LTRIM(RTRIM(d.Code))) IN (''CS'', ''COL'', ''FM'')');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261201130902_AddTicketCompany'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261201130902_AddTicketCompany', N'10.0.11');
END;

COMMIT;
GO
