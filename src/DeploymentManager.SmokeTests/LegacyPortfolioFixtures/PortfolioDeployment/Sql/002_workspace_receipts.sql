-- MIG-002: add atomic disk operation receipt and backup classification.
-- Apply after 001_baseline.sql to the dedicated NSPPortfolio database only.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.PB_Workspace',N'U') IS NULL OR OBJECT_ID(N'dbo.PB_Backup',N'U') IS NULL
 THROW 51001,'Apply 001_baseline.sql first.',1;
IF COL_LENGTH(N'dbo.PB_Workspace',N'LastDiskOperation') IS NULL
 ALTER TABLE dbo.PB_Workspace ADD LastDiskOperation nvarchar(150) NULL;
IF COL_LENGTH(N'dbo.PB_Backup',N'RawOnly') IS NULL
 ALTER TABLE dbo.PB_Backup ADD RawOnly bit NOT NULL CONSTRAINT DF_PB_Backup_RawOnly DEFAULT(0) WITH VALUES;
IF NOT EXISTS(SELECT 1 FROM dbo.PB_Schema WHERE [Version]=2)
 INSERT dbo.PB_Schema([Version]) VALUES(2);
COMMIT TRANSACTION;
