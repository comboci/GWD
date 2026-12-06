# V361 — Independent utilities Windows acceptance

Source candidate: f728abe250a2ba0441679802db4f988545613b84
Development scope: comboci/GWD main, UTIL-01A through UTIL-01E.
Status: NOT ACCEPTED. Source checks 61 PASS (A+B 21, C+D 33, E 7); compiled fixtures, build and Windows runtime NOT RUN. No live IIS/SQL changes were made by the source agent.

## Prerequisites and safeguards

Use a disposable Windows VM or separate isolated test machine with a supported .NET SDK, IIS management tools, a throwaway SQL Server instance/database, and a test IIS site with a dedicated folder. Never use Clean IIS or DROP/RESTORE on the operational server for acceptance. Keep independent backup and VM recovery available. Do not run these destructive cases against real project databases. Verify that the exact source SHA is checked out before building.

Suggested owner-side source checks (not executed by the development agent):
- node tests/verify-v361-utilities.cjs
- dotnet run --project tests/IisSafety.Tests/IisSafety.Tests.csproj -c Release
- dotnet build src/DeploymentManager/DeploymentManager.csproj -c Release

Record exact commit, SDK, Windows build, IIS/SQL versions, scenario ID, actual observation, evidence, and PASS/FAIL/BLOCKED/NOT_RUN. Passing source assertions is not a substitute for compiled or runtime acceptance.

| ID | Isolated scenario | Required observation | Runtime result |
|---|---|---|---|
| U01 | Open IIS, SQL and Log without a project | Three independently owned modeless windows; no wizard step change | NOT_RUN |
| U02 | Open all three during Build and Full IIS Deploy | Read/scan/tail remains usable; mutation commands disabled and invocation guard rejects; main cancel remains usable | NOT_RUN |
| U03 | Start a management mutation and attempt Deploy/Auto Deploy/cleanup | No overlapping GWD mutation; shared lease prevents concurrent supported processes | NOT_RUN |
| U04 | Close utility/main during management, then cancel/finish | No silent disposal during active operation; UI recovers afterward | NOT_RUN |
| U05 | New, Existing and saved Full IIS Deploy stages | Project SQL stage retains independent exact connection and IIS provisioning contract | NOT_RUN |
| U06 | DPI 100/150/200%, reduced window, keyboard, high contrast | Toolbars/dialogs reachable; icons have text; no clipped critical confirmation | NOT_RUN |
| I01 | Empty IIS inventory and scan with stopped sites | Correct live sites, bindings, pools and listeners; failure is not empty success | NOT_RUN |
| I02 | Create isolated dedicated site/pool; start/stop/restart; path change | Fresh site ID, correct binding/root, no adoption or payload overwrite | NOT_RUN |
| I03 | Create/edit/delete HTTP bindings; conflicting endpoint | Exact binding scope; conflict blocked; site payload stays intact | NOT_RUN |
| I04 | Delete selected site/pool and referenced pool | Only selected configuration removed; referenced pool rejected; files retained | NOT_RUN |
| I05 | Clean isolated IIS with sample physical files and deliberate access failure | Scoped cleanup and service recovery; no stale valid inventory after partial failure | NOT_RUN |
| I06 | Native IIS config backup and HTTP-only restore | Preview, two confirmations, safety backup, matching hashes/readback and original service state | NOT_RUN |
| I07 | Exclusive-port test HTTPS add/replace/delete; unrelated HTTP.sys entry | Certificate identity/readback and ownership; unrelated mapping unaffected; unsupported shared cases blocked | NOT_RUN |
| S01 | Connect exact instance using Windows/SQL auth; wrong credentials | No implicit fallback; visible/inaccessible catalog state accurate | NOT_RUN |
| S02 | Select database, expand tables/views/procedures, inspect physical files | Correct explicit target and object inventory; inaccessible row clears old target | NOT_RUN |
| S03 | Script with GO, result sets, errors, cancel and database create/drop | Results/messages correct; old catalog invalidated; exact fresh catalog or explicit reconnect; no secret logging | NOT_RUN |
| S04 | Full COPY_ONLY backup to BAK and ZIP; damaged ZIP; verify | SQL checksum/VERIFYONLY plus exact manifest/identity; unsafe archive rejected; no overwrite | NOT_RUN |
| S05 | Restore as new to dedicated paths | Verified ONLINE, file layout/family; collisions blocked | NOT_RUN |
| S06 | Create, attach, detach, drop and move ordinary disposable database | Correct file ownership; mandatory safety BAK where required; original move files retained; failure reported | NOT_RUN |
| S07 | Restore existing same-family backup; wrong-family/changed layout | Typed confirmation/safety BAK; exact approved file set and ONLINE; wrong layout/family rejected | NOT_RUN |
| S08 | Active SQL session during destructive operation | No forced disconnect; operation blocked or native NO_WAIT fails safely | NOT_RUN |
| S09 | Discover instances, service start/stop/restart and dependent-service refusal | Exact SCM identity and state; no force-stop unrelated services | NOT_RUN |
| S10 | Signed supported Express setup on disposable machine | Exact new instance; explicit installer action and verified registration; reboot separately reported | NOT_RUN |
| S11 | Mixed Mode, explicit restart, existing enabled sa reset | No implicit restart/sa enablement; fresh nonpooled login verification | NOT_RUN |
| S12 | Create login+user scoped to one database, map, grant/revoke, reset password | No sysadmin/db_owner escalation; actual login access and exact mapped identities checked | NOT_RUN |
| L01 | Live append, split UTF-8/lines, rotation, historical session, pause/resume | No duplicate/partial misrepresentation; no stale in-flight publication after pause | NOT_RUN |
| L02 | Search/highlight, categories, bookmark, next-match, copy, pruning | Correct preview-scoped selection; bookmark expires when row/session leaves retained preview | NOT_RUN |
| L03 | Export full original while tail continues, cancel, existing destination | Original bytes unchanged; exact snapshot, no overwrite and cancel cleanup | NOT_RUN |

## Unqualified advanced features

- IIS: full SSL-aware/FTP/legacy restore, shared SNI and advanced SSL flags, certificate import/export/issuance, localized unsupported netsh layouts, live chain/handshake qualification and detailed IIS service administration. Global Clean is not a generic HTTP.sys certificate-store cleanup tool.
- SQL: advanced differential/log/striped/TDE/FILESTREAM and remote/bulk workflows, point-in-time recovery, arbitrary different-family overwrite, external attach completeness before native attach, broad/custom/server roles and Windows/contained principals. Scoped security reports observed/direct permissions, not universal effective-permission certification. Ordinary external clients are not coordinated by the GWD operation lease.
- Log: bookmarks are session/retained-preview scoped, not persisted across application restarts. Severity is a heuristic, not authoritative parser of every tool output.
- All source features require successful compile and runtime acceptance. No claim that V361 is production-ready.

Next decision: after the isolated matrix, fix failed cases first. Expand advanced scope only when explicitly selected. Do not accept solely on a source-level checklist.
