param([Parameter(Mandatory=$true)][string]$Gui)
$ErrorActionPreference='Stop'
# Separate profile/log root; does not launch a deploy or access IIS/SQL.
$root=Join-Path ([IO.Path]::GetTempPath()) ('gwd-monitor-history-'+[Guid]::NewGuid().ToString('N'))
$logs=Join-Path $root 'Logs'
New-Item -ItemType Directory -Path $logs -Force|Out-Null
$initialRoot=$env:GWDM_APPDATA_ROOT
$first=$null;$second=$null
function Check($ok,$name){if(!$ok){throw "FAIL: $name"}; Write-Output "PASS: $name"}
try {
    $env:GWDM_APPDATA_ROOT=$root
    $ids=@([Guid]::NewGuid().ToString('N'),[Guid]::NewGuid().ToString('N'))
    foreach($index in 0..1){
        $path=Join-Path $logs ('cli-run-'+$ids[$index]+'.log')
        $now=[DateTimeOffset]::Now.ToString('O')
        @("[CLI START] $now | Project: Monitor fixture $index | Mode: full | Dry run: True",
          "Fixture $index only; no work executed.",
          '[CLI RESULT] SUCCESS | exit code 0 | 522.325 seconds (8 min 42.325 sec)') |
            Set-Content -LiteralPath $path -Encoding utf8
    }
    $first=Start-Process -FilePath $Gui -ArgumentList @('--watch-cli-run',$ids[0]) -PassThru
    $deadline=[DateTime]::UtcNow.AddSeconds(15)
    do {Start-Sleep -Milliseconds 250; $first.Refresh()} until($first.HasExited -or $first.MainWindowHandle -ne 0 -or [DateTime]::UtcNow -gt $deadline)
    Check (!$first.HasExited -and $first.MainWindowHandle -ne 0) 'initial monitor window appeared'
    $second=Start-Process -FilePath $Gui -ArgumentList @('--watch-cli-run',$ids[1]) -PassThru
    Check ($second.WaitForExit(15000) -and $second.ExitCode -eq 0) 'second launch exits without another persistent window'
    $first.Refresh()
    Check (!$first.HasExited -and $first.MainWindowHandle -ne 0) 'original window remains open'
    # Visual acceptance: in this monitor, inspect Run 1 / Run 2, select both,
    # Expand all, Collapse all, compare the two fixture strings and duration.
    Write-Output "Inspect the run tree in the single monitor. PID=$($first.Id); fixture root=$root"
    Write-Output 'Close the fixture monitor after visual acceptance; the two source logs remain available.'
}finally{
    $env:GWDM_APPDATA_ROOT=$initialRoot
}
