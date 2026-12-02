[CmdletBinding()]
param([Parameter(Mandatory)][string]$RequestPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
try {
    $request=Get-Content -LiteralPath $RequestPath -Raw | ConvertFrom-Json
    $apply=[bool]$request.Apply
    $op=[string]$request.Operation
    $expectedActiveProof=if($null -eq $request.PSObject.Properties['ExpectedActiveProof']){''}else{[string]$request.ExpectedActiveProof}
    if($expectedActiveProof -and (-not $apply -or $op -notin @('Activate','Update','FastUpdate','Rollback'))){throw 'Unexpected active release proof.'}
    $provider=if($null -eq $request.PSObject.Properties['DatabaseProvider']){'SqlServer'}else{[string]$request.DatabaseProvider}
    if($provider -cnotin @('SQLite','SqlServer')){throw 'Unsupported database provider.'}
    if($provider -ceq 'SQLite' -and $op -eq 'InitializeSql'){throw 'SQL initialization is disabled for SQLite.'}
    $expectedBackupHash=if($null -eq $request.PSObject.Properties['ExpectedBackupManifestHash']){''}else{[string]$request.ExpectedBackupManifestHash}
    if($expectedBackupHash -and (-not $apply -or $op -ne 'RestoreDrill' -or $expectedBackupHash -notmatch '^[a-fA-F0-9]{64}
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
        if($provider -ceq 'SQLite' -and -not(Test-NspPackageSupportsSqlite $package)){throw 'Package does not support server-only SQLite.'}
        Write-Output ('Verified HTTP package '+$m.releaseId+' / '+$m.files.Count+' files')
    }elseif($op -eq 'Install'){
        $p=@{
            PackageFolder=$package;IPAddress=[string]$request.IPAddress;HttpHost=$hostName
            SqlInstance=$sql;DatabaseProvider=$provider;ManagerUsers=[string[]]@($request.ManagerUsers);ManagerGroups=[string[]]@($request.ManagerGroups)
            ReaderUsers=[string[]]@($request.ReaderUsers);ReaderGroups=[string[]]@($request.ReaderGroups)
        }
        & "$PSScriptRoot\Install-NSPPortfolioIis.ps1" @common @p -Apply:$apply
    }elseif($op -eq 'InitializeSql'){
        & "$PSScriptRoot\Initialize-NSPPortfolioSql.ps1" -SqlInstance $sql -MigrationFolder "$PSScriptRoot\Sql" -DatabaseCreationPolicy ([string]$request.DatabaseCreationPolicy) -DatabaseCreationDirectory ([string]$request.DatabaseCreationDirectory) -HostingRoot $hosting -DataRoot $data -BackupRoot $backup -Apply:$apply
    }elseif($op -eq 'Activate'){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -DatabaseProvider $provider -ExpectedActiveProof $expectedActiveProof -Apply:$apply
    }elseif($op -in @('Update','FastUpdate')){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -DatabaseProvider $provider -PackageFolder $package -Fast:($op -eq 'FastUpdate') -ExpectedActiveProof $expectedActiveProof -Apply:$apply
    }elseif($op -eq 'Health'){
        $lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
        try {
            $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
            $sm=Open-NspIis
            try {
                $active=Assert-NspSite $sm $hosting
                Assert-NspDatabaseProvider $sm.ApplicationPools[$script:NspPool] $provider
                Assert-NspNoInterruptedActivation $hosting
                $binding=$sm.Sites[$script:NspSite].Bindings[0].BindingInformation
                Assert-NspHttpHost $hostName ($binding.Substring(0,$binding.IndexOf(':')))
                $m=Read-NspRelease $active
            }finally{$sm.Dispose()}
            if(-not(Test-NspHttpHealth $hostName $m.releaseId -ExpectedProvider $provider)){throw 'HTTP health or running release identity failed.'}
            Assert-NspActiveRelease $hosting $active $m.releaseId
            Write-Output ('Verified active HTTP release '+$m.releaseId)
        }finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
    }elseif($op -eq 'Rollback'){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -DatabaseProvider $provider -ReleaseId ([string]$request.ReleaseId) -ExpectedActiveProof $expectedActiveProof -Apply:$apply
    }elseif($op -eq 'Backup'){
        if($provider -ceq 'SQLite'){
            & "$PSScriptRoot\Invoke-NSPPortfolioSqliteRecovery.ps1" @common -Operation Backup -Apply:$apply
        }else{
            & "$PSScriptRoot\Backup-NSPPortfolio.ps1" @common -SqlInstance $sql -Apply:$apply
        }
    }elseif($op -eq 'RestoreDrill'){
        $restoreRoot=[string]$request.RestoreRoot
        $backupFolder=[string]$request.BackupFolder
        Assert-SeparatePaths @($hosting,$data,$backup,$restoreRoot)
        Assert-SeparatePaths @($hosting,$data,$backupFolder,$restoreRoot)
        if($provider -ceq 'SQLite'){
            & "$PSScriptRoot\Invoke-NSPPortfolioSqliteRecovery.ps1" @common -Operation RestoreDrill -BackupFolder $backupFolder -RestoreRoot $restoreRoot -ExpectedBackupManifestHash $expectedBackupHash -Apply:$apply
        }else{
            & "$PSScriptRoot\Test-NSPPortfolioRestore.ps1" -BackupFolder $backupFolder -RestoreRoot $restoreRoot -SqlInstance $sql -ExpectedBackupManifestHash $expectedBackupHash -Apply:$apply
        }
    }
    Write-Output ('PORTFOLIO_OPERATION_OK '+$op+' apply='+$apply)
    exit 0
}catch{
    Write-Error -ErrorAction Continue $_
    exit 1
}
)){throw 'Unexpected restore manifest proof.'}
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
        if($provider -ceq 'SQLite' -and -not(Test-NspPackageSupportsSqlite $package)){throw 'Package does not support server-only SQLite.'}
        Write-Output ('Verified HTTP package '+$m.releaseId+' / '+$m.files.Count+' files')
    }elseif($op -eq 'Install'){
        $p=@{
            PackageFolder=$package;IPAddress=[string]$request.IPAddress;HttpHost=$hostName
            SqlInstance=$sql;DatabaseProvider=$provider;ManagerUsers=[string[]]@($request.ManagerUsers);ManagerGroups=[string[]]@($request.ManagerGroups)
            ReaderUsers=[string[]]@($request.ReaderUsers);ReaderGroups=[string[]]@($request.ReaderGroups)
        }
        & "$PSScriptRoot\Install-NSPPortfolioIis.ps1" @common @p -Apply:$apply
    }elseif($op -eq 'InitializeSql'){
        & "$PSScriptRoot\Initialize-NSPPortfolioSql.ps1" -SqlInstance $sql -MigrationFolder "$PSScriptRoot\Sql" -DatabaseCreationPolicy ([string]$request.DatabaseCreationPolicy) -DatabaseCreationDirectory ([string]$request.DatabaseCreationDirectory) -HostingRoot $hosting -DataRoot $data -BackupRoot $backup -Apply:$apply
    }elseif($op -eq 'Activate'){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -DatabaseProvider $provider -ExpectedActiveProof $expectedActiveProof -Apply:$apply
    }elseif($op -in @('Update','FastUpdate')){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -DatabaseProvider $provider -PackageFolder $package -Fast:($op -eq 'FastUpdate') -ExpectedActiveProof $expectedActiveProof -Apply:$apply
    }elseif($op -eq 'Health'){
        $lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
        try {
            $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
            $sm=Open-NspIis
            try {
                $active=Assert-NspSite $sm $hosting
                Assert-NspDatabaseProvider $sm.ApplicationPools[$script:NspPool] $provider
                Assert-NspNoInterruptedActivation $hosting
                $binding=$sm.Sites[$script:NspSite].Bindings[0].BindingInformation
                Assert-NspHttpHost $hostName ($binding.Substring(0,$binding.IndexOf(':')))
                $m=Read-NspRelease $active
            }finally{$sm.Dispose()}
            if(-not(Test-NspHttpHealth $hostName $m.releaseId -ExpectedProvider $provider)){throw 'HTTP health or running release identity failed.'}
            Assert-NspActiveRelease $hosting $active $m.releaseId
            Write-Output ('Verified active HTTP release '+$m.releaseId)
        }finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
    }elseif($op -eq 'Rollback'){
        & "$PSScriptRoot\Activate-NSPPortfolioRelease.ps1" -HostingRoot $hosting -HttpHost $hostName -DatabaseProvider $provider -ReleaseId ([string]$request.ReleaseId) -ExpectedActiveProof $expectedActiveProof -Apply:$apply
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
