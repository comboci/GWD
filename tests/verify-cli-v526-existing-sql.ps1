param([Parameter(Mandatory=$true)][string]$CliExecutable)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$root=Join-Path ([IO.Path]::GetTempPath()) ('gwd-v526-args-'+[Guid]::NewGuid().ToString('N'))
$previous=$env:GWDM_APPDATA_ROOT
try {
 $env:GWDM_APPDATA_ROOT=$root
 foreach($argsList in @(
   ,@('validate','--project','fake','--reuse-hosted-sql')
   ,@('deploy','--project','fake','--mode','full','--non-interactive','--reuse-hosted-sql','true')
   ,@('deploy','--project','fake','--mode','direct','--non-interactive','--reuse-hosted-sql')
   ,@('deploy','--project','fake','--mode','full','--non-interactive','--reuse-hosted-sql','--reuse-hosted-sql')
 )) {
   $out=& $CliExecutable @argsList --output json
   $exitCode=$LASTEXITCODE
   $r=($out -join "`n") | ConvertFrom-Json
   if($exitCode -ne 2 -or $r.exitCode -ne 2 -or $r.success -or !(($r.errors -join ' ') -like '*reuse-hosted-sql*')){throw 'Malformed credential reuse was not rejected.'}
   if(Test-Path -LiteralPath $root){throw 'Malformed credential request initialized real operations.'}
 }
 Write-Output 'PASS: four malformed reuse-hosted-sql requests rejected before app data.'
 exit 0
}finally{$env:GWDM_APPDATA_ROOT=$previous}
