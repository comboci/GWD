param([Parameter(Mandatory=$true)][string]$CliExe, [Parameter(Mandatory=$true)][string]$EvidenceRoot)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Must run under a standard Windows token.'}
$cli = (Resolve-Path -LiteralPath $CliExe).Path
if(Test-Path -LiteralPath $EvidenceRoot){throw 'Use a fresh evidence root.'}
$root = Join-Path $EvidenceRoot 'fixture with spaces'
$app = Join-Path $EvidenceRoot 'app-data'
$locks = Join-Path $app 'LocalBuildLocks'
$static = Join-Path $root 'static app'
$web = Join-Path $root 'web app'
$project = Join-Path $web 'Fixture.csproj'
$settings = Join-Path $app 'settings.json'
$destination = Join-Path $EvidenceRoot 'publish output'
$oldRoot=$env:GWDM_APPDATA_ROOT
$pass=0
function Check($condition,[string]$name){if(!$condition){throw "FAIL: $name"};$script:pass++;Write-Host "PASS: $name"}
function Invoke-Cli([string]$name,[string[]]$argv,[int]$expectedExit){
    $stderr = Join-Path $EvidenceRoot ($name+'.stderr.log')
    $stdout = & $cli @argv --output json 2> $stderr
    $code=$LASTEXITCODE
    $stdout | Set-Content -LiteralPath (Join-Path $EvidenceRoot ($name+'.json')) -Encoding utf8
    $result=($stdout -join "`n") | ConvertFrom-Json
    Check ($code -eq $expectedExit -and $result.exitCode -eq $expectedExit -and $result.success -eq ($expectedExit -eq 0)) "$name exit and JSON"
    return $result
}
try {
    foreach($dir in @($static,$web,$locks)){New-Item -ItemType Directory -Path $dir -Force | Out-Null}
    $env:GWDM_APPDATA_ROOT=$app
    '{}' | Set-Content -LiteralPath $settings -Encoding utf8
    '<!doctype html><title>Fixture</title>' | Set-Content -LiteralPath (Join-Path $static 'index.html') -Encoding utf8
    $key=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($static.ToUpperInvariant())))
    $lock=Join-Path $locks ($key+'.lock')
    'legacy lock identity' | Set-Content -LiteralPath $lock -Encoding utf8
    (Get-Item -LiteralPath $lock).IsReadOnly=$true
    $prior=(Get-FileHash -LiteralPath $lock).Hash
    $writeDenied=$false
    try{$f=[IO.File]::Open($lock,'Open','ReadWrite','None');$f.Dispose()}catch [UnauthorizedAccessException]{$writeDenied=$true}
    Check $writeDenied 'legacy read-only file rejects old read/write request'
    $argsStatic=@('compile','--source',$static,'--startup-project',(Join-Path $static 'index.html'),'--configuration','Release')
    $null=Invoke-Cli '01-legacy-read-only' $argsStatic 0
    Check ((Get-FileHash -LiteralPath $lock).Hash -eq $prior) 'existing lock bytes unchanged'
    $held=[IO.File]::Open($lock,'Open','Read','None')
    try{$null=Invoke-Cli '02-concurrent' $argsStatic 1}finally{$held.Dispose()}
    $null=Invoke-Cli '03-after-release' $argsStatic 0
    $marker=$lock+'.compile-recovery'
    'prior interruption evidence' | Set-Content -LiteralPath $marker -Encoding utf8
    $h=(Get-FileHash -LiteralPath $marker).Hash
    $r=Invoke-Cli '04-recovery' $argsStatic 3
    Check ($r.data.artifactStatus -eq 'RECOVERY_REQUIRED' -and (Get-FileHash -LiteralPath $marker).Hash -eq $h) 'recovery not bypassed or cleared'
    # Only remove the marker this test created in its unique fixture directory.
    Remove-Item -LiteralPath $marker
    '{invalid json' | Set-Content -LiteralPath $settings -Encoding utf8
    $h=(Get-FileHash -LiteralPath $settings).Hash
    $null=Invoke-Cli '05-unreadable-compile' $argsStatic 2
    $null=Invoke-Cli '06-unreadable-publish' @('publish-only','--source',$web,'--startup-project',$project,'--destination',$destination) 2
    Check ((Get-FileHash -LiteralPath $settings).Hash -eq $h -and !(Test-Path -LiteralPath $destination)) 'unreadable settings preserve original and produce no publish'
    '{}' | Set-Content -LiteralPath $settings -Encoding utf8
    '<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>' | Set-Content -LiteralPath $project -Encoding utf8
    'var app = WebApplication.CreateBuilder(args).Build(); app.MapGet("/", () => "synthetic"); app.Run();' | Set-Content -LiteralPath (Join-Path $web 'Program.cs') -Encoding utf8
    $argsWeb=@('compile','--source',$web,'--startup-project',$project,'--configuration','Release')
    $r=Invoke-Cli '07-native-build' $argsWeb 0
    Check ($r.data.compilerExitCode -eq 0 -and $r.data.artifactStatus -eq 'SUCCESS' -and !$r.data.deploymentPerformed -and (Test-Path -LiteralPath (Join-Path $web 'bin\Release\net10.0\Fixture.dll'))) 'native build completes with no deployment'
    $r=Invoke-Cli '08-native-publish' @('publish-only','--source',$web,'--startup-project',$project,'--configuration','Release','--destination',$destination) 0
    Check ($r.data.artifactStatus -eq 'SUCCESS' -and !$r.data.deploymentPerformed -and (Test-Path -LiteralPath (Join-Path $destination 'Fixture.dll'))) 'publish to isolated destination'
    $null=Invoke-Cli '09-overlap-rejected' @('publish-only','--source',$web,'--startup-project',$project,'--destination',(Join-Path $web 'forbidden-publish')) 1
    Check (!(Test-Path -LiteralPath (Join-Path $web 'forbidden-publish'))) 'source overlap rejected without writing'
    $null=Invoke-Cli '10-drive-root-rejected' @('publish-only','--source',$web,'--startup-project',$project,'--destination',([IO.Path]::GetPathRoot($web))) 1
    $used=@([IO.DriveInfo]::GetDrives() | ForEach-Object {$_.Name.Substring(0,1).ToUpperInvariant()})
    $letter=@('Z','Y','X','W','V','U','T') | Where-Object {$_ -notin $used} | Select-Object -First 1
    if($letter){
        $drive=$letter+':'
        & subst.exe $drive $root | Out-Null
        if($LASTEXITCODE -eq 0){
            try {
                $aliasDestination=$drive+'\forbidden-publish'
                $null=Invoke-Cli '11-subst-rejected' @('publish-only','--source',$web,'--startup-project',$project,'--destination',$aliasDestination) 1
                Check (!(Test-Path -LiteralPath (Join-Path $root 'forbidden-publish'))) 'SUBST alias rejected without writing'
            } finally {
                & subst.exe $drive /D | Out-Null
                if($LASTEXITCODE -ne 0){throw 'Could not release the test-only drive alias.'}
            }
        } else { Write-Host 'SKIP: standard Windows token cannot create a temporary SUBST alias.' }
    } else { Write-Host 'SKIP: no free test drive letter.' }
    'invalid CSharp fixture!!!' | Set-Content -LiteralPath (Join-Path $web 'Program.cs') -Encoding utf8
    $r=Invoke-Cli '12-native-compiler-failure' $argsWeb 1
    Check ($r.data.compilerExitCode -eq 1 -and $r.data.artifactStatus -eq 'FAILED' -and !$r.data.deploymentPerformed) 'actual compiler exit propagated'
    Check ((Get-FileHash -LiteralPath $lock).Hash -eq $prior) 'lock identity preserved through all cases'
    Write-Output "PASS_COUNT=$pass; Administrator=False; evidence=$EvidenceRoot"
} finally { $env:GWDM_APPDATA_ROOT=$oldRoot }
