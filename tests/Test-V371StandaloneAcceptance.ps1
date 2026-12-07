param([Parameter(Mandatory=$true)][string]$CliExe)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'BLOCKED: run with a regular Windows user and .NET 10 SDK.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'BLOCKED: use a non-elevated terminal.' }
$exe = (Resolve-Path -LiteralPath $CliExe).Path
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('GwdV371Fixture-' + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $sandbox 'input'
$web = Join-Path $source 'Nested Web'
$output = Join-Path $sandbox 'publish'
$static = Join-Path $sandbox 'static'
$logs = Join-Path $sandbox 'evidence'
$project = Join-Path $web 'Fixture.csproj'
$originalRoot = $env:GWDM_APPDATA_ROOT
try {
    foreach ($directory in @($web, $static, $logs)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
    $env:GWDM_APPDATA_ROOT = Join-Path $sandbox 'app-data'
    @'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $project -Encoding UTF8
    'var app = WebApplication.CreateBuilder(args).Build(); app.MapGet("/", () => "synthetic"); app.Run();' |
        Set-Content -LiteralPath (Join-Path $web 'Program.cs') -Encoding UTF8
    '<!doctype html><title>Standalone fixture</title><p>Temporary synthetic data only.</p>' |
        Set-Content -LiteralPath (Join-Path $static 'index.html') -Encoding UTF8
    function Invoke-Fixture([string]$Name, [string[]]$Arguments, [bool]$MustSucceed) {
        $stdout = Join-Path $logs ($Name + '.json')
        $stderr = Join-Path $logs ($Name + '.log')
        $flags = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
        $parameters = @{ FilePath=$exe; ArgumentList=$flags; WorkingDirectory=$sandbox; Wait=$true;
            PassThru=$true; RedirectStandardOutput=$stdout; RedirectStandardError=$stderr }
        $process = Start-Process @parameters
        $result = Get-Content -LiteralPath $stdout -Raw | ConvertFrom-Json
        if (($process.ExitCode -eq 0) -ne $MustSucceed -or [bool]$result.success -ne $MustSucceed) {
            throw "$Name failed expectation; native exit $($process.ExitCode); see $stderr"
        }
        return $result
    }
    $compiled = Invoke-Fixture '01-compile' @('compile','--source',$source,'--startup-project',$project,'--output','json') $true
    if ($compiled.data.compilerExitCode -ne 0 -or $compiled.data.deploymentPerformed -ne $false -or
        -not (Test-Path -LiteralPath (Join-Path $web 'bin\Release\net10.0\Fixture.dll'))) {
        throw 'Compile Only did not prove the expected fixture output.'
    }
    $directBuilds = @($compiled.data.compilePerformance.directInvocations | Where-Object { $_.arguments -like 'build *' })
    if ($directBuilds.Count -ne 1 -or $directBuilds[0].workingDirectory -ne $web -or
        $directBuilds[0].arguments -notlike '*-p:DeployOnBuild=false*' -or
        @($compiled.data.compilePerformance.directInvocations | Where-Object { $_.arguments -like 'publish *' }).Count -ne 0) {
        throw 'Compile Only invoked the wrong command count, options or working directory.'
    }
    $validated = Invoke-Fixture '02-static' @('compile','--source',$static,'--startup-project',(Join-Path $static 'index.html'),'--output','json') $true
    if ($validated.data.operation -ne 'VALIDATION_ONLY' -or $null -ne $validated.data.compilerExitCode) {
        throw 'Static validation was confused with execution of a compiler.'
    }
    $publishArgs = @('publish-only','--source',$source,'--startup-project',$project,'--destination',$output,'--output','json')
    $null = Invoke-Fixture '03-publish' $publishArgs $true
    $receipt = Join-Path $output '.gwd-publish-owner.json'
    if (-not (Test-Path -LiteralPath $receipt -PathType Leaf)) { throw 'Missing publish ownership receipt.' }
    $ownedDll = Join-Path $output 'Fixture.dll'
    $null = Invoke-Fixture '04-republish' $publishArgs $true
    $before = (Get-FileHash -LiteralPath $ownedDll).Hash
    'operator fixture: unknown file must remain' | Set-Content -LiteralPath (Join-Path $output 'unknown.txt')
    $null = Invoke-Fixture '05-reject-unknown' $publishArgs $false
    if (-not (Test-Path -LiteralPath (Join-Path $output 'unknown.txt')) -or
        (Get-FileHash -LiteralPath $ownedDll).Hash -ne $before) { throw 'Unknown output was overwritten.' }
    Write-Host "PASS: standalone fixture; evidence: $logs"
} finally {
    $env:GWDM_APPDATA_ROOT = $originalRoot
    Write-Host "Isolated fixture retained for evidence: $sandbox"
}
