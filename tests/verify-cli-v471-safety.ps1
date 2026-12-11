param(
    [Parameter(Mandatory = $true)]
    [string]$CliExecutable
)

$ErrorActionPreference = 'Stop'
# These cases must reject before profile loading, application data, or any engine work.
$PSNativeCommandUseErrorActionPreference = $false
$isolated = Join-Path ([System.IO.Path]::GetTempPath()) ('gwd-v471-cli-' + [Guid]::NewGuid().ToString('N'))
$previous = $env:GWDM_APPDATA_ROOT
try {
    $env:GWDM_APPDATA_ROOT = $isolated
    $cases = @(
        @{ Argv = @('direct-publish', '--non-interactive', 'false'); Error = '--non-interactive is a switch' },
        @{ Argv = @('deploy', '--non-interactive', 'false'); Error = '--non-interactive is a switch' },
        @{ Argv = @('deploy', '--non-interactive', '--no-auto-rollback', 'false'); Error = '--no-auto-rollback is a switch' },
        @{ Argv = @('rollback', '--non-interactive', '--to'); Error = '--to requires a named backup or latest' },
        @{ Argv = @('backups', 'restore', '--non-interactive', '--to'); Error = '--to requires a named backup or latest' },
        @{ Argv = @('backups', 'create'); Error = 'require --non-interactive' }
    )
    foreach ($case in $cases) {
        $argv = $case.Argv + @('--output', 'json')
        $stdout = & $CliExecutable @argv
        if ($LASTEXITCODE -ne 2) { throw ('Expected exit 2: ' + ($case.Argv -join ' ')) }
        $result = ($stdout -join "`n") | ConvertFrom-Json
        if ($result.success -or $result.exitCode -ne 2 -or -not (($result.errors -join ' ') -like ('*' + $case.Error + '*'))) {
            throw ('Expected argument rejection: ' + ($case.Argv -join ' '))
        }
        if (Test-Path -LiteralPath $isolated) { throw 'Malformed request unexpectedly initialized app data.' }
    }
    Write-Output 'PASS: malformed mutating CLI arguments stop before profile lookup and engine setup.'
}
finally {
    $env:GWDM_APPDATA_ROOT = $previous
}
