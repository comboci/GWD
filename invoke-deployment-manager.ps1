# The root DeploymentManager.exe is the WinForms launcher, not the CLI.
# Only call the separately packaged CLI. Never fall back to the GUI.
$exe = Join-Path $PSScriptRoot 'cli\DeploymentManager.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    [Console]::Error.WriteLine("Packaged headless CLI not found: $exe")
    exit 9
}
& $exe @args
$deploymentManagerExitCode = $LASTEXITCODE
if ($null -eq $deploymentManagerExitCode) { $deploymentManagerExitCode = 1 }
exit $deploymentManagerExitCode
