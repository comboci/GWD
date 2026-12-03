-- MIG-003 additive schema; apply after 001 and 002 to dedicated NSPPortfolio only.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF NOT EXISTS(SELECT 1 FROM dbo.PB_Schema WHERE [Version]=2)
 THROW 51001,'Apply 001 and 002 first.',1;
IF COL_LENGTH(N'dbo.PB_Page',N'PagePayload') IS NULL
 ALTER TABLE dbo.PB_Page ADD PagePayload nvarchar(max) NULL
  CONSTRAINT CK_PB_Page_Json CHECK(PagePayload IS NULL OR ISJSON(PagePayload)=1);
IF COL_LENGTH(N'dbo.PB_Page',N'PageRevision') IS NULL
 ALTER TABLE dbo.PB_Page ADD PageRevision bigint NULL;
IF NOT EXISTS(SELECT 1 FROM dbo.PB_Schema WHERE [Version]=3)
 INSERT dbo.PB_Schema([Version]) VALUES(3);
COMMIT TRANSACTION;
