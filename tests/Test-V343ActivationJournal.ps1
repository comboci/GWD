# Windows synthetic activation journal regression; does not open IIS or SQL.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot\..\src\DeploymentManager\PortfolioDeployment\NSPPortfolio.Common.ps1"
$root=Join-Path ([IO.Path]::GetTempPath()) ('GwdV343Journal-'+[guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path (Join-Path $root 'releases'))
$script:passed=0
function Check([bool]$ok,[string]$name){if(-not $ok){throw $name};$script:passed++;Write-Output "PASS $name"}
function Reject([scriptblock]$action,[string]$name){$failed=$false;try{& $action}catch{$failed=$true};Check $failed $name}
try{
    $journal=Join-Path $root 'activation-fixture.json'
    $result=$journal+'.result'
    $id=[guid]::NewGuid().ToString('N')
    $j=[ordered]@{status='PREPARED';activationId=$id;siteId=42;old=(Join-Path $root 'releases/A');next=(Join-Path $root 'releases/B');priorRunning=$true}
    $r=[ordered]@{status='HEALTHY';activationId=$id;siteId=42;old=$j.old;next=$j.next;attempted=$j.next}
    Write-NspActivationReceipt $journal $j
    Reject {Assert-NspNoInterruptedActivation $root} 'missing result blocks retry'
    Write-NspActivationReceipt $result $r
    Assert-NspNoInterruptedActivation $root
    Check $true 'healthy journal accepted'
    $hash=(Get-FileHash -LiteralPath $result).Hash
    Reject {Write-NspActivationReceipt $result $r} 'existing completion receipt not overwritten'
    Check ((Get-FileHash -LiteralPath $result).Hash -ceq $hash) 'completion bytes unchanged'
    function Replace-FixtureResult {Remove-Item -LiteralPath $result;Write-NspActivationReceipt $result $r}
    $r.status='NOT_ACCEPTED';Replace-FixtureResult
    Reject {Assert-NspNoInterruptedActivation $root} 'NOT_ACCEPTED blocks retry'
    $r.status='HEALTHY';$r.siteId=43;Replace-FixtureResult
    Reject {Assert-NspNoInterruptedActivation $root} 'foreign site ID rejected'
    $r.siteId=42;$r.activationId=[guid]::NewGuid().ToString('N');Replace-FixtureResult
    Reject {Assert-NspNoInterruptedActivation $root} 'foreign activation ID rejected'
    $r.activationId=$id;$r.next=Join-Path $root 'releases/C';Replace-FixtureResult
    Reject {Assert-NspNoInterruptedActivation $root} 'wrong release path rejected'
    Set-Content -LiteralPath $result -Value '{"status":' -Encoding UTF8
    Reject {Assert-NspNoInterruptedActivation $root} 'truncated result rejected'
    $r.next=$j.next;$r.status='ROLLED_BACK_HEALTHY';Replace-FixtureResult
    Assert-NspNoInterruptedActivation $root;Check $true 'verified running rollback accepted'
    $r.status='ROLLED_BACK_STOPPED';Replace-FixtureResult
    Reject {Assert-NspNoInterruptedActivation $root} 'stopped result cannot hide originally running site'
    $j.priorRunning=$false;Remove-Item -LiteralPath $journal;Write-NspActivationReceipt $journal $j
    Assert-NspNoInterruptedActivation $root;Check $true 'verified stopped rollback accepted'
    $j.next=Join-Path $root 'foreign';$r.attempted=$j.next
    Remove-Item -LiteralPath $journal;Write-NspActivationReceipt $journal $j;Replace-FixtureResult
    Reject {Assert-NspNoInterruptedActivation $root} 'foreign release path refused'
    # Legacy successful journals lack site/activation IDs.
    Remove-Item -LiteralPath $journal,$result
    $j.next=Join-Path $root 'releases/B'
    Write-NspActivationReceipt $journal ([ordered]@{status='PREPARED';old=$j.old;next=$j.next;priorRunning=$true})
    Write-NspActivationReceipt $result ([ordered]@{status='HEALTHY';old=$j.old;next=$j.next})
    Assert-NspNoInterruptedActivation $root;Check $true 'legacy verified journal accepted'
    Write-Output "$script:passed Windows synthetic journal checks passed; no IIS or SQL executed."
}finally{Remove-Item -LiteralPath $root -Recurse -Force}
