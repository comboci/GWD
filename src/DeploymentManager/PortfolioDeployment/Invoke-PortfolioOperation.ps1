[CmdletBinding()]
param([Parameter(Mandatory)][string]$RequestPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
try {
    $request=Get-Content -LiteralPath $RequestPath -Raw | ConvertFrom-Json
    $apply=[bool]$request.Apply
    $op=[string]$request.Operation
    if($op -notin @('Validate','Install','InitializeSql','Activate','Update','FastUpdate','Health','Rollback','Backup','RestoreDrill')){throw 'Unsupported operation.'}
    if($apply -and $op -in @('Validate','Health')){throw 'Read-only operation cannot Apply.'}
    . "$PSScriptRoot\NSPPortfolio.Common.ps1"
    if($apply){Assert-Administrator}
    $hosting=[string]$request.HostingRoot
    $data=[string]$request.DataRoot
    $backup=[string]$request.BackupRoot
    $sql=[string]$request.SqlInstance
    $hostName=[string]$request.HttpHost
    $package=[string]$request.PackageFolder
    $common=@{HostingRoot=$hosting;DataRoot=$data;BackupRoot=$backup}
    if($op -eq 'Validate'){
        $m=Read-NspRelease $package
        Write-Output ('Verified HTTP package '+$m.releaseId+' / '+$m.files.Count+' files')
    }elseif($op -eq 'Install'){
        $p=@{
            PackageFolder=$package;IPAddress=[string]$request.IPAddress;HttpHost=$hostName
            SqlInstance=$sql;ManagerUsers=[string[]]@($request.ManagerUsers);ManagerGroups=[string[]]@($request.ManagerGroups)
            ReaderUsers=[string[]]@($request.ReaderUsers);ReaderGroups=[string[]]@($request.ReaderGroups)
        }
        & "$PSScriptRoot\Install-NSPPortfolioIis.ps1" @common @p -Apply:$apply
    }elseif($op -eq 'InitializeSql'){
        & "$PSScriptRoot\Initialize-NSPPortfolioSql.ps1" -SqlInstance $sql -MigrationFolder "$PSScriptRoot\Sql" -DatabaseCreationPolicy ([string]$request.DatabaseCreationPolicy) -DatabaseCreationDirectory ([string]$request.DatabaseCreationDirectory) -HostingRoot $hosting -DataRoot $data -BackupRoot $backup -Apply:$apply
    }elseif($op -eq 'Activate'){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -Apply:$apply
    }elseif($op -in @('Update','FastUpdate')){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -PackageFolder $package -Fast:($op -eq 'FastUpdate') -Apply:$apply
    }elseif($op -eq 'Health'){
        $lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
        try {
            $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
            $sm=Open-NspIis
            try {
                $active=Assert-NspSite $sm $hosting
                Assert-NspNoInterruptedActivation $hosting
                $binding=$sm.Sites[$script:NspSite].Bindings[0].BindingInformation
                Assert-NspHttpHost $hostName ($binding.Substring(0,$binding.IndexOf(':')))
                $m=Read-NspRelease $active
            }finally{$sm.Dispose()}
            if(-not(Test-NspHttpHealth $hostName $m.releaseId)){throw 'HTTP health or running release identity failed.'}
            Assert-NspActiveRelease $hosting $active $m.releaseId
            Write-Output ('Verified active HTTP release '+$m.releaseId)
        }finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
    }elseif($op -eq 'Rollback'){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -ReleaseId ([string]$request.ReleaseId) -Apply:$apply
    }elseif($op -eq 'Backup'){
        & "$PSScriptRoot\Backup-NSPPortfolio.ps1" @common -SqlInstance $sql -Apply:$apply
    }elseif($op -eq 'RestoreDrill'){
        & "$PSScriptRoot\Test-NSPPortfolioRestore.ps1" -BackupFolder ([string]$request.BackupFolder) -RestoreRoot ([string]$request.RestoreRoot) -SqlInstance $sql -Apply:$apply
    }
    Write-Output ('PORTFOLIO_OPERATION_OK '+$op+' apply='+$apply)
    exit 0
}catch{
    Write-Error -ErrorAction Continue $_
    exit 1
}
