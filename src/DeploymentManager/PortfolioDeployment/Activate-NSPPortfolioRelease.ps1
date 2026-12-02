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
        $pool=$sm.ApplicationPools[$script:NspPool]
        Assert-NspDatabaseProvider $pool $DatabaseProvider
        $dataEntry=@($pool.GetCollection('environmentVariables')|Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DataRoot'})
        if($dataEntry.Count -ne 1){throw 'Ambiguous installed persistent data root.'}
        $liveData=Get-SafeLocalPath ([string]$dataEntry[0].GetAttributeValue('value'))
        if($ExpectedDataRoot -and (Get-SafeLocalPath $ExpectedDataRoot) -ine $liveData){throw 'Selected persistent data root differs from installed site.'}
        if($ExpectedBackupRoot){
            $ExpectedBackupRoot=Get-SafeLocalPath $ExpectedBackupRoot
            Assert-SeparatePaths @($HostingRoot,$liveData,$ExpectedBackupRoot)
            Assert-OtherSitePaths $sm @($ExpectedBackupRoot)
        }
        Assert-NspNoInterruptedActivation $HostingRoot
        $binding=$sm.Sites[$script:NspSite].Bindings[0].BindingInformation
        $ip=$binding.Substring(0,$binding.IndexOf(':'));Assert-NspHttpHost $HttpHost $ip
        $siteState=[string]$sm.Sites[$script:NspSite].State
        $poolState=[string]$sm.ApplicationPools[$script:NspPool].State
        if($siteState -cnotin @('Started','Stopped') -or $poolState -cnotin @('Started','Stopped')){throw 'IIS target has a transitional or unknown state; recheck.'}
        $previousRunning=($siteState -ceq 'Started' -and $poolState -ceq 'Started')
        $old=Read-NspRelease $previous
        $activeProof=([string]$sm.Sites[$script:NspSite].Id+'|'+[string]$old.releaseId+'|'+$siteState+'|'+$poolState)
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
                Assert-NspActiveRelease $HostingRoot $previous $old.releaseId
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
    # Durable evidence before a path switch. Do not automatically delete releases or data.
    $journal=Join-Path $HostingRoot ('activation-'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'-'+[guid]::NewGuid().ToString('N')+'.json')
    [pscustomobject]@{status='PREPARED';old=$previous;next=$next;priorRunning=$previousRunning;createdUtc=[DateTime]::UtcNow.ToString('O')} |
        ConvertTo-Json | Set-Content -LiteralPath $journal -Encoding UTF8
    try {
        Stop-NspOnly $HostingRoot
        if ($next -ine $previous) { Set-NspReleasePath $HostingRoot $previous $next }
        Assert-NspActiveRelease $HostingRoot $next $new.releaseId
        Start-NspOnly $HostingRoot
        if (-not (Test-NspHttpHealth $HttpHost $new.releaseId -ExpectedProvider $DatabaseProvider)) { throw 'HTTP readiness or running release identity failed.' }
        Assert-NspActiveRelease $HostingRoot $next $new.releaseId
        [pscustomobject]@{status='HEALTHY';old=$previous;next=$next;checkedUtc=[DateTime]::UtcNow.ToString('O')} |
            ConvertTo-Json | Set-Content -LiteralPath ($journal+'.result') -Encoding UTF8
        Write-Output 'HTTP health passed. Owner role/access and real browser acceptance remain separate checks.'
    } catch {
        $original=$_
        $recovered=$false
        try {
            Stop-NspOnly $HostingRoot
            $sm=Open-NspIis
            try{$actual=Assert-NspSite $sm $HostingRoot}finally{$sm.Dispose()}
            if ($actual -ine $next -and $actual -ine $previous) { throw 'Unexpected concurrent path change; manual recovery required.' }
            if ($actual -ine $previous) { [void](Read-NspRelease $previous);Assert-NspInventory $previous $old.files $script:NspManifest;Set-NspReleasePath $HostingRoot $actual $previous }
            if ($previousRunning -and $next -ine $previous) {
                Assert-NspActiveRelease $HostingRoot $previous $old.releaseId
                Start-NspOnly $HostingRoot;$recovered=Test-NspHttpHealth $HttpHost $old.releaseId -ExpectedProvider $DatabaseProvider
                if(-not $recovered){Stop-NspOnly $HostingRoot}
            }
        } catch { Write-Warning ('Rollback not verified: '+$_.Exception.Message);try{Stop-NspOnly $HostingRoot}catch{Write-Warning 'Could not verify dedicated target stopped.'} }
        [pscustomobject]@{status=if($recovered){'ROLLED_BACK_HEALTHY'}else{'NOT_ACCEPTED'};old=$previous;attempted=$next;reason=$original.Exception.Message} |
            ConvertTo-Json | Set-Content -LiteralPath ($journal+'.result') -Encoding UTF8
        throw $original
    }
} finally { if($locked){$lock.ReleaseMutex()};$lock.Dispose() }
