# V361 — Independent management utilities / stage UTIL-01A

Owner request: independent IIS, SQL Server and Log utilities available even with no project selected and while a deployment is in progress. Full IIS Deploy retains its own SQL and IIS setup stages.

## Reference patterns

- IIS Administration: https://github.com/microsoft/IIS.Administration — independent resources for sites, bindings and pools; inventory and management are separate.
- dbatools: https://dbatools.io/ — backup, restore, instance administration, migration and security operations.
- DBeaver: https://github.com/dbeaver/dbeaver — connection-local object navigator, SQL script editor, result tabs and confirmations.
- LogExpert: https://github.com/LogExperts/LogExpert — tailing, filtering, search, sessions and export patterns.
- NSPOffice's DatabaseBackupBundle.cs is a later-stage reference for native SQL backup verification and ZIP manifests. No application-specific code copied into GWD.

## Implemented source slice

Three native WinForms owned modeless windows, one per utility; no Wizard navigation or source readiness prerequisite. Explicit project IIS target settings and project SQL settings remain separate. Use local, separate command runners to avoid attaching utility commands to deployment build performance/code-quality state. Read-only inventory and log viewing remain available during deploy. For this stage, all management mutations, including arbitrary scripts, are conservatively exclusive with deployment/build via the Wizard flag and existing global operation lease. Clean IIS obtains its own existing lease. Utility mutation invalidates observations but never rewrites the selected project or source credentials.

IIS: websites, HTTP(S) bindings, pools, active TCP listeners; port-specific read-only conflict/reservation checks; verified existing Clean IIS service with two confirmations. No claim that matching a port proves process ownership. The independent clean does not adopt a new project target.

SQL: separate endpoint/authentication/session, explicit encryption and optional certificate trust, local instance discovery, visible sys.databases including inaccessible/system catalog states, server identity check on re-open, object tree with tables/views/procedures/functions/synonyms/users/roles, physical SQL file list and local verified folder browsing. Generate a SELECT preview, paste/load/save SQL, execute selected text or whole script with explicit target confirmation, GO lexical batch splitting, bounded results and messages, cancellation; no query text/credentials/results in the deployment audit log. No script sandbox; login permissions govern cross-catalog access. Earlier committed statements may survive errors/cancellation. SQLCMD directives, repeated GO, multi-tab editors, columns/DDL and advanced syntax features remain outside this slice.

Log: current or historical session, bounded UTF-8 tail, live pause, text/category filter, find, export complete original snapshot outside managed logs; no deletion. Uses existing reader and export code.

## Remaining stages — not implemented or accepted in V361

UTIL-01B: site/pool/binding CRUD and configuration backup/restore with identity/conflict/lease checks; share the existing verified initial provisioning contract with Full IIS Deploy.
UTIL-01C: native backup, verified ZIP, restore, attach, detach, drop, move, safe physical storage workflows.
UTIL-01D: SQL installation/services/reset and login/user/role management. No implicit sysadmin grants.
UTIL-01E: additional log functions (bookmarks/highlighting), integration and real Windows acceptance, including modeless windows, UI/DPI, deployment concurrency, cancel/failure and regression coverage.

Run the pure parser/source tests and Windows build. On isolated SQL/IIS only, validate three windows can open during deployment, read operations work while arbitrary mutation commands stay blocked, no utility changes wizard profile, query results and errors accurately reported, two selected SQL servers never share credentials/evidence, and log rotation follows the active session. V361 is a source candidate; no operational database or IIS changes, build or Windows acceptance performed by the source agent.

## UTIL-01B1 — independent IIS management

Implemented native per-tab management commands: create empty stopped website+pool via the shared Full IIS initial configuration script; start/stop/restart website; edit stopped single-root website physical path; delete selected stopped website configuration (retain files); create/edit stopped unused pool runtime, start/stop/recycle, delete stopped unused pools; add/edit HTTP and delete selected/all HTTP(S) bindings. Fresh scan captures configuration hash, local redirection hash and site IDs. Global mutation gate, per-target locks and unresolved-marker block protect configuration changes; every configuration mutation creates a verified configuration backup first and checks the requested postcondition in a reopened ServerManager. Configuration backup inventory and manual backup added. No automatic payload deletion or adoption of project settings. New site creation requires a dedicated empty path and unused port; existing Full Deploy staging/activation remains separate. HTTPS add/edit, full configuration restore (including backup scope/restore proof), detailed service management and any finer target-scoped concurrency are intentionally pending. This is a source candidate; no actual IIS command, build or Windows acceptance run by the development agent.

## UTIL-01B2 — configuration restore and HTTPS

Read-only preview of selected local AppCmd backup (current/target site IDs, bindings, physical paths and pools; no raw config or credentials), double confirmation, full reviewed file-set hashes, matching verified safety backup, original IIS service state lease, native AppCmd restore `/stop:false`, restored byte hashes and fresh site/pool readback. Supports local HTTP-only configurations and standard applicationHost/administration/redirection files with unchanged redirection; blocks HTTPS/FTP/legacy metabase or unknown files, shared configuration, unresolved evidence and occupied ports. Missing content is not restored. HTTPS is a separate workflow: local machine My/WebHosting certificate list, private key/date/EKU/hostname checks, new exclusive-port IP or SNI binding and same-endpoint/same-store certificate replacement; readback of MWA and HTTP.sys, other SSL mappings unchanged. Strict English netsh layout only; unknown/CCS, shared endpoints, advanced flags and IPv6-specific binding creation are blocked. Existing HTTPS deletion is guarded and reports residual mappings, never forcibly removes them. No PFX import/export, certificate issuance, chain/live handshake verification, shared SNI port management or automatic TLS rollback. Backup does not include TLS mappings/private keys. References: Microsoft Learn AppCmd and IIS binding/SSL documentation; Mike Volodarsky AppCmd restore /stop:false. Windows execution and compiled tests NOT_RUN.

B2 source review: explicit shared engine fields across partials, strict HTTP.sys parser with IIS application ID and pre-mutation snapshot recheck; HTTPS deletion requires matched exclusive mapping and ordinary SSL flags. Unsupported inherited restore binding collections blocked; redirection hash verified after restore. Added synthetic parser fixtures to IisSafety.Tests (not compiled/run).
