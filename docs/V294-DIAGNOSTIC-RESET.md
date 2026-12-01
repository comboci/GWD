# V294 — Clear all logs and diagnostics

Actions > Clear All Logs & Diagnostics... is available while the wizard is idle. After explicit confirmation, it rotates the current session, clears the six manager-owned diagnostic stores (Logs, ErrorReports, CrashReports, InternalDiagnostics, CodeQuality and History including indexes), and clears live log, session notifications and performance history. The operation runs off the UI thread; newly generated activity remains available in a fresh session. Other known running GWD/CLI processes are rejected; close all other instances, including renamed or dotnet-hosted copies, before using shared history cleanup.

Only approved diagnostic directories are enumerated. Reparse points, overlapping profile paths and misplaced recovery/lock markers are rejected. Locked or inaccessible files are reported as partial failures and can be retried. Empty subdirectories are removed nonrecursively; the roots are preserved.

Deployment settings, project profiles, dependency repository/cache, hosted files, databases, keyrings, backups, prior deployment outcome and all IIS attempt journals/markers are deliberately retained. An unresolved attempt must never be made to appear safe by clearing logs. Manually exported copies outside the diagnostic stores remain untouched.

Verification: node tests/verify-v294-diagnostic-reset.cjs. Isolated Windows smoke: dotnet run --project src/DeploymentManager.SmokeTests -c Release -- --diagnostic-reset. Build and live Windows acceptance NOT_RUN in the editing session.
