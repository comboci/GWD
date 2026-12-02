[CmdletBinding()]
param(
    [string]$SqlInstance='localhost',
    [string]$MigrationFolder=(Join-Path $PSScriptRoot 'Sql'),
    [switch]$Apply
)
. "$PSScriptRoot\NSPPortfolio.Common.ps1"
. "$PSScriptRoot\NSPPortfolio.Sql.ps1"
Assert-NspLocalSql $SqlInstance
$MigrationFolder=Get-SafeLocalPath $MigrationFolder
$names=@('001_baseline.sql','002_workspace_receipts.sql','003_page_assets.sql')
foreach($name in $names){if(-not(Test-Path -LiteralPath (Join-Path $MigrationFolder $name) -PathType Leaf)){throw ('Missing migration '+$name)}}
if(-not $Apply){Write-Output 'PLAN: create/use only NSPPortfolio; migrations 001/002/003; least-privilege IIS AppPool\NSPPortfolioPool. No SQL changes.';return}
Assert-Administrator
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
try {
    $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
    $sm=Open-NspIis
    try {
        if($null -eq $sm.ApplicationPools[$script:NspPool] -or $null -eq $sm.Sites[$script:NspSite]){throw 'Provision dedicated stopped IIS site/pool first.'}
        if([string]$sm.ApplicationPools[$script:NspPool].State -ne 'Stopped' -or [string]$sm.Sites[$script:NspSite].State -ne 'Stopped'){throw 'Stop only the dedicated Portfolio target before provisioning SQL.'}
        foreach($site in $sm.Sites){if($site.Name -ne $script:NspSite){foreach($app in $site.Applications){if($app.ApplicationPoolName -eq $script:NspPool){throw 'Pool is shared.'}}}}
    }finally{$sm.Dispose()}
    $master=Open-NspSql $SqlInstance
    try {
        Invoke-NspSql $master @'
IF DB_ID(N'NSPPortfolio') IS NULL
    CREATE DATABASE [NSPPortfolio];
'@
    }finally{$master.Dispose()}
    $db=Open-NspSql $SqlInstance 'NSPPortfolio'
    try {
        Invoke-NspSql $db @'
IF DB_NAME() <> N'NSPPortfolio' THROW 51010,'Wrong database.',1;
IF EXISTS(SELECT 1 FROM sys.tables WHERE is_ms_shipped=0 AND
    (SCHEMA_NAME(schema_id)<>N'dbo' OR name NOT IN
      (N'PB_Schema',N'PB_Workspace',N'PB_Project',N'PB_Portfolio',N'PB_Page',N'PB_Asset',N'PB_ProjectAsset',N'PB_Backup')))
    THROW 51011,'Non-Portfolio tables detected; provisioning refused.',1;
IF OBJECT_ID(N'dbo.PB_Schema',N'U') IS NOT NULL
    IF EXISTS(SELECT 1 FROM dbo.PB_Schema WHERE [Version]>3) THROW 51012,'Newer schema; downgrade refused.',1;
'@
        foreach($name in $names) {
            $sql="IF DB_NAME() <> N'NSPPortfolio' THROW 51010,'Wrong database.',1;"+[Environment]::NewLine+
                (Get-Content -LiteralPath (Join-Path $MigrationFolder $name) -Raw)
            Invoke-NspSql $db $sql
        }
        Assert-NspSchema $db
    }finally{$db.Dispose()}
    $master=Open-NspSql $SqlInstance
    try {
        Invoke-NspSql $master @'
IF SUSER_ID(N'IIS APPPOOL\NSPPortfolioPool') IS NULL
    CREATE LOGIN [IIS APPPOOL\NSPPortfolioPool] FROM WINDOWS;
IF IS_SRVROLEMEMBER(N'sysadmin',N'IIS APPPOOL\NSPPortfolioPool')=1
    THROW 51013,'Runtime login must not be sysadmin.',1;
'@
    }finally{$master.Dispose()}
    $db=Open-NspSql $SqlInstance 'NSPPortfolio'
    try {
        Invoke-NspSql $db @'
IF DB_NAME() <> N'NSPPortfolio' THROW 51010,'Wrong database.',1;
IF DATABASE_PRINCIPAL_ID(N'IIS APPPOOL\NSPPortfolioPool') IS NULL
    CREATE USER [IIS APPPOOL\NSPPortfolioPool] FOR LOGIN [IIS APPPOOL\NSPPortfolioPool];
IF DATABASE_PRINCIPAL_ID(N'PB_Runtime') IS NULL CREATE ROLE [PB_Runtime] AUTHORIZATION dbo;
IF EXISTS(SELECT 1 FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id=m.role_principal_id
          WHERE m.member_principal_id=DATABASE_PRINCIPAL_ID(N'IIS APPPOOL\NSPPortfolioPool') AND r.name<>N'PB_Runtime')
    THROW 51014,'Runtime user has unexpected database roles.',1;
GRANT SELECT ON dbo.PB_Schema TO [PB_Runtime];
GRANT SELECT,INSERT,UPDATE ON dbo.PB_Workspace TO [PB_Runtime];
GRANT SELECT,INSERT,UPDATE,DELETE ON dbo.PB_Project TO [PB_Runtime];
GRANT SELECT,INSERT,UPDATE,DELETE ON dbo.PB_Portfolio TO [PB_Runtime];
GRANT SELECT,INSERT,UPDATE,DELETE ON dbo.PB_Page TO [PB_Runtime];
GRANT SELECT,INSERT ON dbo.PB_Asset TO [PB_Runtime];
GRANT SELECT,INSERT ON dbo.PB_ProjectAsset TO [PB_Runtime];
GRANT SELECT,INSERT ON dbo.PB_Backup TO [PB_Runtime];
IF NOT EXISTS(SELECT 1 FROM sys.database_role_members WHERE role_principal_id=DATABASE_PRINCIPAL_ID(N'PB_Runtime')
 AND member_principal_id=DATABASE_PRINCIPAL_ID(N'IIS APPPOOL\NSPPortfolioPool'))
 ALTER ROLE [PB_Runtime] ADD MEMBER [IIS APPPOOL\NSPPortfolioPool];
'@
    }finally{$db.Dispose()}
    Write-Output 'NSPPortfolio schema 3 and scoped runtime grants applied. No other database changed.'
}finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
