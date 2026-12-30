param([Parameter(Mandatory=$true)][string]$Cli, [string]$Project)
$ErrorActionPreference='Stop'
function Invoke-Observed([string[]]$Arguments){
    $psi=[Diagnostics.ProcessStartInfo]::new($Cli)
    $psi.UseShellExecute=$false
    $psi.RedirectStandardOutput=$true
    $psi.RedirectStandardError=$true
    foreach($arg in $Arguments){$psi.ArgumentList.Add($arg)}
    $proc=[Diagnostics.Process]::Start($psi)
    try {
        $stdout=$proc.StandardOutput.ReadToEndAsync()
        $stderr=$proc.StandardError.ReadToEndAsync()
        if(!$proc.WaitForExit(60000)){throw 'CLI dry-run exceeded test timeout; do not kill an unknown operation.'}
        if(!$stdout.Wait(5000) -or !$stderr.Wait(5000)){throw 'FAIL: observer held CLI output pipes open after CLI exit'}
        [pscustomobject]@{Code=$proc.ExitCode; Json=($stdout.Result|ConvertFrom-Json); Stderr=$stderr.Result}
    }finally{$proc.Dispose()}
}
function Check($ok,$name){if(!$ok){throw "FAIL: $name"}; Write-Output "PASS: $name"}
function Check-Duration($log,$json){
    $match=[regex]::Match($log,'(?m)^\[CLI RESULT\] (?:SUCCESS|FAILED) \| exit code \d+ \| (\d+\.\d{3}) seconds \((\d+) min (\d+\.\d{3}) sec\)\r?$')
    Check $match.Success 'result has seconds and minutes/seconds'
    $culture=[Globalization.CultureInfo]::InvariantCulture
    $total=[double]::Parse($match.Groups[1].Value,$culture)
    $minutes=[int]$match.Groups[2].Value
    $seconds=[double]::Parse($match.Groups[3].Value,$culture)
    Check ($seconds -ge 0 -and $seconds -lt 60 -and [math]::Abs($total-($minutes*60+$seconds)) -lt 0.0005 -and [math]::Abs($total-$json.durationSeconds) -lt 0.0005) 'duration agrees with unchanged CLI JSON'
}
$unknown='gwd-monitor-regression-'+[Guid]::NewGuid().ToString('N')
$failure=Invoke-Observed @('deploy','--project',$unknown,'--mode','full','--non-interactive','--dry-run','--show-ui','--output','json')
Check ($failure.Code -eq 9 -and !$failure.Json.success -and $failure.Json.exitCode -eq 9) 'unknown profile returns CLI failure and clean JSON'
$match=[regex]::Match($failure.Stderr,'(?m)^\[CLI MONITOR\] (.*cli-run-[a-f0-9]{32}\.log)\r?$')
Check $match.Success 'unique monitor log reported on stderr'
$path=$match.Groups[1].Value.Trim()
$log=Get-Content -LiteralPath $path -Raw
Check ($log.Contains($unknown) -and $log.Contains('Dry run: True') -and $log.Contains('[CLI RESULT] FAILED | exit code 9')) 'log contains identity, dry-run label and actual failure'
Check-Duration $log $failure.Json
$bad=Invoke-Observed @('deploy','--project',$unknown,'--dry-run','--non-interactive','--show-ui','--show-ui','--output','json')
Check ($bad.Code -eq 2 -and !$bad.Stderr.Contains('[CLI MONITOR]')) 'duplicate switch fails before observer or deployment'
$badValue=Invoke-Observed @('deploy','--project',$unknown,'--dry-run','--non-interactive','--show-ui','yes','--output','json')
Check ($badValue.Code -eq 2 -and !$badValue.Stderr.Contains('[CLI MONITOR]')) 'value rejected for switch'
$headless=Invoke-Observed @('deploy','--project',$unknown,'--mode','full','--non-interactive','--dry-run','--output','json')
Check ($headless.Code -eq 9 -and !$headless.Stderr.Contains('[CLI MONITOR]')) 'default CLI remains headless'
if($Project){
    $ok=Invoke-Observed @('deploy','--project',$Project,'--mode','full','--non-interactive','--reuse-hosted-sql','--dry-run','--show-ui','--output','json')
    Check ($ok.Code -eq 0 -and $ok.Json.data.dryRun -eq $true -and $ok.Json.data.existingSqlVerified -eq $true) 'existing project read-only dry-run'
    $match=[regex]::Match($ok.Stderr,'(?m)^\[CLI MONITOR\] (.*cli-run-[a-f0-9]{32}\.log)\r?$')
    Check $match.Success 'success run has unique log'
    $successLog=Get-Content -LiteralPath $match.Groups[1].Value.Trim() -Raw
    Check ($successLog.Contains($Project) -and $successLog.Contains('[CLI RESULT] SUCCESS | exit code 0')) 'actual success visible in log'
    Check ($successLog.Contains('[CLI STAGE] Existing SQL target verified.') -and $successLog.Contains('No build, IIS or database change was performed.')) 'real preflight stages and no-mutation boundary are logged'
    Check-Duration $successLog $ok.Json
}
