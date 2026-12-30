# Deployment Manager CLI (V529)

`cli\DeploymentManager.exe` inside a versioned release (or `dotnet cli\DeploymentManager.dll`) is the official headless entry point. `invoke-deployment-manager.ps1` in that release invokes only this CLI and returns its native exit code. The release-root `DeploymentManager.exe` and `GenericWeb.DeploymentManager.exe` are WinForms launchers, not CLI tools. The CLI remains headless by default. Optional Full Deploy --show-ui launches a separate, read-only live log viewer, with the same single CLI operation and unchanged stdout/exit-code contract. Compile Only and Publish Only must run under a standard Windows token; actual local IIS operations require Administrator. Existing checkout lock identities are shared by both interfaces and may be exclusively opened for read by standard users; no lock or recovery marker is removed to bypass an access failure.

## Command-prompt visibility

Launch the elevated GUI directly using `GenericWeb.DeploymentManager.exe --project "NSP Office"` to open a uniquely saved project without the Open Project picker. It does not initiate deployment.

For Full Deploy (or non-mutating dry run) add `--show-ui` to the CLI command. The dedicated log window shows the project, mode, progress, and final CLI exit code. Closing it does not cancel the CLI. Default headless behavior and JSON stdout are preserved. Each run has a separate redacted live log. If the read-only monitor is already open for the same Windows user, session and settings root, the new run is added to its tree rather than opening another window. Expand or collapse runs, select a previous log, or jump to the newest run. The final result shows both total seconds and minutes/seconds.

## First-time project registration

Open `GenericWeb.DeploymentManager.exe` once as Administrator, select the source and deployment settings, and start a deployment or Fast Local Test. V54 saves a secret-free project profile under `%ProgramData%\NSP\DeploymentManager\Projects`. Passwords and tokens are never stored in this project profile.

The stable release location is configured in the GUI under **Settings → Manager release/output folder** (or with `GWDM_MANAGER_ROOT`). Run `publish-latest.ps1` after a successful source update; it refreshes `latest` only after restore and publish succeed.

For isolated automation/tests, `GWDM_APPDATA_ROOT` can select a different settings root.

## Commands

```powershell
& ".\cli\DeploymentManager.exe" projects list --output json
& ".\cli\DeploymentManager.exe" project show --project "NSP Office" --output json
& ".\cli\DeploymentManager.exe" validate --project "NSP Office" --output json
& ".\cli\DeploymentManager.exe" publish --project "NSP Office" --output json
& ".\cli\DeploymentManager.exe" deploy --project "NSP Office" --mode full --non-interactive --output json
& ".\cli\DeploymentManager.exe" deploy --project "NSP Office" --mode fast --non-interactive --output json
& ".\cli\DeploymentManager.exe" deploy --project "NSP Office" --mode full --non-interactive --dry-run --output json
& ".\cli\DeploymentManager.exe" status --project "NSP Office" --output json
& ".\cli\DeploymentManager.exe" health-check --project "NSP Office" --output json
& ".\cli\DeploymentManager.exe" backups list --project "NSP Office" --output json
& ".\cli\DeploymentManager.exe" rollback --project "NSP Office" --to latest --non-interactive --output json
```

Use `--result-file "C:\Temp\deploy-result.json"` to write the final JSON to a file. Operational messages go to stderr. With `--output json`, stdout contains one final JSON document.

Actual deploy and rollback require `--non-interactive` and an elevated PowerShell. Dry-run performs no build, backup, IIS action, or target-file change. In a non-elevated shell it can complete inspection but reports `readyForActualDeploy: false`.

`status`, `health-check`, and `validate` observe the local computer only. For a `Remote IIS Server` profile they return exit code 2 and do not query local IIS or HTTP as a substitute for the remote target.
The local `deploy` (`full`, `direct`, `fast`, `prepared`), `direct-publish`, and `prepared-copy` commands also reject an explicit `Remote IIS Server` profile with exit code 2, including dry runs. Standalone `publish` is not an IIS operation.
`backups create`, `backups restore`, and `rollback` require a local IIS profile. An explicit remote profile returns exit code 2 before backup lookup or IIS inspection. `backups list` remains an inventory of configured filesystem backup directories, not a remote IIS check.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | Successful |
| 1 | General failure |
| 2 | Invalid input or settings |
| 3 | Build/publish failed |
| 4 | Backup failed |
| 5 | Deploy or standalone health/rollback failed |
| 6 | Health check failed; automatic rollback succeeded |
| 7 | Health check and rollback both failed |
| 8 | Administrator access missing |
| 9 | Project, backup, or IIS site not found |
| 10 | Another operation is running for the project |

## Successful JSON example

```json
{
  "success": true,
  "operation": "deploy",
  "project": "NSP Office",
  "exitCode": 0,
  "warnings": [],
  "errors": [],
  "data": {
    "mode": "full",
    "targetPath": "C:\\inetpub\\wwwroot",
    "backupPath": "D:\\NSPBackups\\NSP Office\\20260909-120000-76.0.0",
    "previousVersion": "76.0.0",
    "deployedVersion": "77.0.0",
    "healthCheck": { "url": "http://localhost/api/v1/health", "statusCode": 200, "passed": true },
    "rolledBack": false
  }
}
```

## Failure JSON example

```json
{
  "success": false,
  "operation": "validate",
  "project": "NSP Office",
  "exitCode": 8,
  "warnings": [],
  "errors": ["Administrator access is required."],
  "data": {}
}
```

## Safety behavior

- A global named mutex prevents concurrent operations for the same project.
- Build/publish completes in staging before IIS files change.
- `web.config`, the main API DLL, and frontend output are validated.
- Backup file count and total bytes are verified.
- Configured production appsettings files are copied into staging before activation.
- The shared engine stops the IIS site/application pool before file activation.
- Health check uses timeout and retry; failed health triggers rollback unless `--no-auto-rollback` is supplied.
- Logs and JSON are redacted for password/token/connection-string labels.

### Publish Only (V362)

`publish-only --source ABSOLUTE_CHECKOUT --startup-project ABSOLUTE_CSPROJ --destination ABSOLUTE_FOLDER`
uses the local SDK project directly. Use optional `--configuration`, `--dependency-mode`,
`--framework`, `--runtime`, and `--self-contained` as needed. Release and Native (Neutral)
are the defaults. This is separate from Direct IIS Publish and does not deploy.
With JSON output, the artifact result distinguishes `SUCCESS`, `VALIDATION_ONLY`, `FAILED`, `CANCELLED`, and `RECOVERY_REQUIRED` as applicable. Compile Only and Publish Only preserve any observed performance trace on recognized failure, cancellation, and recovery paths. The artifact `compilerExitCode` remains `null` when the compiler response is unknown or no compiler ran; this does not change the process exit code or imply any deploy.

For standard artifact commands (`compile`, `publish-only`, `publish-folder`, and `publish`), each of `--project`, `--source`, `--startup-project`, and `--destination` may be supplied at most once (case-insensitive). Ambiguous selections fail with exit code 2 before loading a profile or starting a tool. This does not change legacy IIS deploy or copy arguments.

### Exact existing SQL preflight (V526)

For dedicated local Full Deploy using an existing SQL database, the CLI verifies the exact application connection and database *before* build or activation. A dry-run under Administrator also performs this read-only SQL verification. `--reuse-hosted-sql` is an explicit switch for an existing dedicated local IIS Full Deploy: it verifies the actual IIS physical path matches the saved target, reads the active application declaration, rejects any different instance/catalog/authentication/login, and retains the verified connection only in process memory. No credential is accepted through arguments or stored in the profile; no reset, fallback login, database creation or connection output is allowed by this option. Without the switch the selected source declaration must provide matching credentials. A dry-run performs no build, backup, IIS action or target-file mutation.
