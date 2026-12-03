-- NSP Portfolio Builder Server: additive initial schema.
-- Run against an EMPTY, DEDICATED database (recommended: NSPPortfolio).
-- Never run this script against NSPOffice's database.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.PB_Schema',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Schema(
   [Version] int NOT NULL CONSTRAINT PK_PB_Schema PRIMARY KEY,
   AppliedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_PB_Schema_Time DEFAULT SYSUTCDATETIME()
 );
END;
IF OBJECT_ID(N'dbo.PB_Workspace',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Workspace(
   Id tinyint NOT NULL CONSTRAINT PK_PB_Workspace PRIMARY KEY
     CONSTRAINT CK_PB_Workspace_Single CHECK(Id=1),
   Revision bigint NOT NULL CONSTRAINT CK_PB_Workspace_Revision CHECK(Revision>=1),
   Payload nvarchar(max) NOT NULL CONSTRAINT CK_PB_Workspace_Json CHECK(ISJSON(Payload)=1),
   UpdatedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_PB_Workspace_Time DEFAULT SYSUTCDATETIME(),
   UpdatedBy nvarchar(200) NOT NULL
 );
END;
IF OBJECT_ID(N'dbo.PB_Project',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Project(
   Id nvarchar(150) NOT NULL CONSTRAINT PK_PB_Project PRIMARY KEY,
   Name nvarchar(250) NOT NULL,
   Position int NOT NULL,
   UpdatedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_PB_Project_Time DEFAULT SYSUTCDATETIME()
 );
 CREATE INDEX IX_PB_Project_Position ON dbo.PB_Project(Position,Id);
END;
IF OBJECT_ID(N'dbo.PB_Portfolio',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Portfolio(
   ProjectId nvarchar(150) NOT NULL,
   Id nvarchar(150) NOT NULL,
   Name nvarchar(250) NOT NULL,
   Position int NOT NULL,
   CONSTRAINT PK_PB_Portfolio PRIMARY KEY(ProjectId,Id),
   CONSTRAINT FK_PB_Portfolio_Project FOREIGN KEY(ProjectId) REFERENCES dbo.PB_Project(Id) ON DELETE CASCADE
 );
 CREATE INDEX IX_PB_Portfolio_Position ON dbo.PB_Portfolio(ProjectId,Position,Id);
END;
IF OBJECT_ID(N'dbo.PB_Page',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Page(
   ProjectId nvarchar(150) NOT NULL,
   PortfolioId nvarchar(150) NOT NULL,
   Id nvarchar(150) NOT NULL,
   Title nvarchar(250) NOT NULL,
   Position int NOT NULL,
   CONSTRAINT PK_PB_Page PRIMARY KEY(ProjectId,PortfolioId,Id),
   CONSTRAINT FK_PB_Page_Portfolio FOREIGN KEY(ProjectId,PortfolioId)
     REFERENCES dbo.PB_Portfolio(ProjectId,Id) ON DELETE CASCADE
 );
 CREATE INDEX IX_PB_Page_Position ON dbo.PB_Page(ProjectId,PortfolioId,Position,Id);
END;
IF OBJECT_ID(N'dbo.PB_Asset',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Asset(
   Sha256 char(64) NOT NULL CONSTRAINT PK_PB_Asset PRIMARY KEY,
   MediaType varchar(40) NOT NULL,
   Bytes bigint NOT NULL CONSTRAINT CK_PB_Asset_Bytes CHECK(Bytes>0),
   CreatedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_PB_Asset_Time DEFAULT SYSUTCDATETIME()
 );
END;
IF OBJECT_ID(N'dbo.PB_ProjectAsset',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_ProjectAsset(
   ProjectId nvarchar(150) NOT NULL,
   AssetSha256 char(64) NOT NULL,
   CONSTRAINT PK_PB_ProjectAsset PRIMARY KEY(ProjectId,AssetSha256),
   CONSTRAINT FK_PB_ProjectAsset_Project FOREIGN KEY(ProjectId) REFERENCES dbo.PB_Project(Id) ON DELETE CASCADE,
   CONSTRAINT FK_PB_ProjectAsset_Asset FOREIGN KEY(AssetSha256) REFERENCES dbo.PB_Asset(Sha256)
 );
 CREATE INDEX IX_PB_ProjectAsset_Sha ON dbo.PB_ProjectAsset(AssetSha256);
END;
IF OBJECT_ID(N'dbo.PB_Backup',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.PB_Backup(
   Id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PB_Backup PRIMARY KEY,
   Name nvarchar(250) NOT NULL,
   WorkspaceRevision bigint NOT NULL,
   Payload nvarchar(max) NOT NULL CONSTRAINT CK_PB_Backup_Json CHECK(ISJSON(Payload)=1),
   CreatedBy nvarchar(200) NOT NULL,
   CreatedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_PB_Backup_Time DEFAULT SYSUTCDATETIME()
 );
 CREATE INDEX IX_PB_Backup_Recent ON dbo.PB_Backup(CreatedAtUtc DESC,Id DESC);
END;
IF NOT EXISTS(SELECT 1 FROM dbo.PB_Schema WHERE [Version]=1)
 INSERT dbo.PB_Schema([Version]) VALUES(1);
COMMIT TRANSACTION;
