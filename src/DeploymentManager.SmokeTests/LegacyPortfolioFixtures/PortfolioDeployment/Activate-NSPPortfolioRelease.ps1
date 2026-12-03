[CmdletBinding(DefaultParameterSetName='Current')]
param(
    [string]$HostingRoot='D:\NSPPortfolio',
    [Parameter(Mandatory)][string]$HttpHost,
    [ValidateSet('SQLite','SqlServer')][string]$DatabaseProvider='SqlServer',
    [Parameter(ParameterSetName='New',Mandatory)][string]$PackageFolder,
    [Parameter(ParameterSetName='Retained',Mandatory)][ValidatePattern('^0\.4\.[0-9]+-[a-f0-9]{12}$')][string]$ReleaseId,
    [string]$ExpectedActiveProof='',
    [string]$ExpectedReleaseManifestHash='',
    [string]$ExpectedDataRoot='',
    [string]$ExpectedBackupRoot='',
    [string]$ExpectedSqlInstance='',
    [switch]$Apply,
    [switch]$Fast
)
. "$PSScriptRoot\NSPPortfolio.Common.ps1"
$HostingRoot=Get-SafeLocalPath $HostingRoot
if ($Apply) { Assert-Administrator }
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
try {
    $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
    $sm=Open-NspIis
    try {
        $previous=Assert-NspSite $sm $HostingRoot
        $liveData=Assert-NspTargetProfile $sm $HostingRoot $DatabaseProvider $ExpectedDataRoot $ExpectedBackupRoot $ExpectedSqlInstance
        if($ExpectedBackupRoot){$ExpectedBackupRoot=Get-SafeLocalPath $ExpectedBackupRoot}
        Assert-NspNoInterruptedActivation $HostingRoot
        $binding=$sm.Sites[$script:NspSite].Bindings[0].BindingInformation
        $ip=$binding.Substring(0,$binding.IndexOf(':'));Assert-NspHttpHost $HttpHost $ip
        $siteState=[string]$sm.Sites[$script:NspSite].State
        $poolState=[string]$sm.ApplicationPools[$script:NspPool].State
        if($siteState -cnotin @('Started','Stopped') -or $poolState -cnotin @('Started','Stopped')){throw 'IIS target has a transitional or unknown state; recheck.'}
        if($siteState -cne $poolState){throw 'Site/pool states differ; verify a stable matching state before activation.'}
        $previousRunning=($siteState -ceq 'Started' -and $poolState -ceq 'Started')
        $siteId=[long]$sm.Sites[$script:NspSite].Id
        $oldManifestHash=(Get-FileHash -LiteralPath (Join-Path $previous $script:NspManifest) -Algorithm SHA256).Hash
        $old=Read-NspRelease $previous $oldManifestHash
        $activeProof=([string]$siteId+'|'+[string]$old.releaseId+'|'+$siteState+'|'+$poolState)
        if($ExpectedActiveProof -and (-not $Apply -or $ExpectedActiveProof -cne $activeProof)){
            throw 'The previously planned active release, IIS identity or state changed. Check / Plan again before mutation.'
        }
        Write-Output ('GWD_ACTIVE_PROOF='+$activeProof)
        $next=$previous;$new=$old
        if ($PSCmdlet.ParameterSetName -eq 'New') {
            $source=Get-SafeLocalPath $PackageFolder;Assert-SeparatePaths @($source,$HostingRoot,$liveData)
            if($ExpectedBackupRoot){Assert-SeparatePaths @($source,$ExpectedBackupRoot)}
            Assert-OtherSitePaths $sm @($source)
            $new=Read-NspRelease $source $ExpectedReleaseManifestHash;$next=Join-Path (Join-Path $HostingRoot 'releases') $new.releaseId
        } elseif ($PSCmdlet.ParameterSetName -eq 'Retained') {
            $next=Join-Path (Join-Path $HostingRoot 'releases') $ReleaseId
            $new=Read-NspRelease $next $ExpectedReleaseManifestHash
            if ($new.releaseId -cne $ReleaseId) { throw 'Retained release identity mismatch.' }
        }
        if($DatabaseProvider -ceq 'SQLite'){
            $candidate=if($PSCmdlet.ParameterSetName -eq 'New'){$source}else{$next}
            if(-not(Test-NspPackageSupportsSqlite $candidate)){throw 'Requested release does not support installed SQLite provider.'}
        }
        # A true no-op is permitted only for an identical already-running
        # immutable package with independent HTTP readiness and identity proof.
        if($Fast -and $PSCmdlet.ParameterSetName -eq 'New' -and $next -ieq $previous -and $previousRunning){
            [void](Read-NspRelease $previous $ExpectedReleaseManifestHash)
            Assert-NspInventory $previous $new.files $script:NspManifest
            if(Test-NspHttpHealth $HttpHost $old.releaseId -ExpectedProvider $DatabaseProvider){
                Assert-NspActiveRelease $HostingRoot $previous $old.releaseId $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
                Write-Output ('FAST_NOOP: identical verified active release '+$old.releaseId+'; no stop, start, copy or database mutation.')
                return
            }
        }
        [pscustomobject]@{mode=if($Apply){'activate'}else{'plan'};site=$script:NspSite;pool=$script:NspPool;
            old=$old.releaseId;next=$new.releaseId;health=('http://'+$HttpHost+':5088/api/health');dataRollback=$false} | ConvertTo-Json
        if(-not $Apply){return}
    } finally { $sm.Dispose() }
    if ($PSCmdlet.ParameterSetName -eq 'New') { $next=Copy-NspRelease $source $HostingRoot $ExpectedReleaseManifestHash }
    $copied=Read-NspRelease $next $ExpectedReleaseManifestHash
    if($copied.releaseId -cne $new.releaseId -or $copied.commit -cne $new.commit){throw 'Selected release changed after planning.'}
    # Recheck the exact pre-copy target before any journal or mutation.
    $sm=Open-NspIis
    try{
        [void](Assert-NspOperationIdentity $sm $HostingRoot $siteId $previous $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance)
        if([string]$sm.Sites[$script:NspSite].State -cne $siteState -or [string]$sm.ApplicationPools[$script:NspPool].State -cne $poolState){throw 'IIS state changed during release copy.'}
        [void](Read-NspRelease $previous $oldManifestHash)
        Assert-NspNoInterruptedActivation $HostingRoot
    }finally{$sm.Dispose()}
    $activationId=[guid]::NewGuid().ToString('N')
    $journal=Join-Path $HostingRoot ('activation-'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'-'+$activationId+'.json')
    Write-NspActivationReceipt $journal ([ordered]@{status='PREPARED';activationId=$activationId;siteId=$siteId;old=$previous;next=$next;priorRunning=$previousRunning;createdUtc=[DateTime]::UtcNow.ToString('O')})
    try {
        Stop-NspOnly $HostingRoot $siteId $previous $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
        if ($next -ine $previous) { Set-NspReleasePath $HostingRoot $previous $next $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance }
        Assert-NspActiveRelease $HostingRoot $next $new.releaseId $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
        Start-NspOnly $HostingRoot $siteId $next $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
        if (-not (Test-NspHttpHealth $HttpHost $new.releaseId -ExpectedProvider $DatabaseProvider)) { throw 'HTTP readiness or running release identity failed.' }
        Assert-NspActiveRelease $HostingRoot $next $new.releaseId $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
        Write-NspActivationReceipt ($journal+'.result') ([ordered]@{status='HEALTHY';activationId=$activationId;siteId=$siteId;old=$previous;next=$next;checkedUtc=[DateTime]::UtcNow.ToString('O')})
        Write-Output 'HTTP health passed. Owner role/access and real browser acceptance remain separate checks.'
    } catch {
        $original=$_
        $status='NOT_ACCEPTED'
        try {
            # Never stop an externally substituted target, even on failure.
            $sm=Open-NspIis
            try{$actual=Assert-NspOperationIdentity $sm $HostingRoot $siteId '' $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance}finally{$sm.Dispose()}
            if ($actual -ine $next -and $actual -ine $previous) { throw 'Unexpected concurrent path change; manual recovery required.' }
            [void](Read-NspRelease $previous $oldManifestHash)
            Assert-NspInventory $previous $old.files $script:NspManifest
            Stop-NspOnly $HostingRoot $siteId $actual $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
            if ($actual -ine $previous) { Set-NspReleasePath $HostingRoot $actual $previous $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance }
            Assert-NspActiveRelease $HostingRoot $previous $old.releaseId $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
            if ($previousRunning) {
                Start-NspOnly $HostingRoot $siteId $previous $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
                if(Test-NspHttpHealth $HttpHost $old.releaseId -ExpectedProvider $DatabaseProvider){
                    Assert-NspActiveRelease $HostingRoot $previous $old.releaseId $siteId $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance
                    $status='ROLLED_BACK_HEALTHY'
                }else{Stop-NspOnly $HostingRoot $siteId $previous $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance}
            }else{
                $sm=Open-NspIis
                try{
                    [void](Assert-NspOperationIdentity $sm $HostingRoot $siteId $previous $DatabaseProvider $liveData $ExpectedBackupRoot $ExpectedSqlInstance)
                    if([string]$sm.Sites[$script:NspSite].State -ceq 'Stopped' -and [string]$sm.ApplicationPools[$script:NspPool].State -ceq 'Stopped'){$status='ROLLED_BACK_STOPPED'}
                }finally{$sm.Dispose()}
            }
        } catch { Write-Warning ('Rollback not verified; no further blind IIS mutation: '+$_.Exception.Message) }
        Write-NspActivationReceipt ($journal+'.result') ([ordered]@{status=$status;activationId=$activationId;siteId=$siteId;old=$previous;attempted=$next;reason=$original.Exception.Message})
        throw $original
    }
} finally { if($locked){$lock.ReleaseMutex()};$lock.Dispose() }
