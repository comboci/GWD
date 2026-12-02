# GWD V309 — Independent candidate (NOT ACCEPTED)

Base: V308 `1f6f40ce52e1b23d3f61534d159ce259cd8f9421`; reviewed V307 `349ed5b25c293bdb71f380cae607b25e34524847`.

## Changes
- Contract-driven adapter registry and safe general wizard dispatch for the reviewed HTTP Schema 3 source/publish ABI. No folder-name or editable application-name dispatch. Existing dedicated menu retained for compatibility.
- Source recipe validation, verified clean Git build scope, dedicated stable workspace, existing configuration-aligned NuGet restore, one explicit restore followed by incremental publish without implicit restore. No npm for Portfolio.
- Dedicated read-only Health and same-release FastUpdate no-op, guarded by manifest hashes, active path, and HTTP release identity; changed package uses existing journaled update/rollback.
- New-install health-route anonymous identity candidate correction, health diagnostics, canonical SQL connection-string keywords in backup. Keep SQL encryption, Windows authentication, HTTP port 5088 and Schema 3.
- Routing smoke fixtures, real disposable SQL/IIS acceptance harness, static guard, runbook, and Project Evolution. Existing generic V305–V308 build optimizations preserved.

## Evidence and gate
- V308 historical CI: build/regression/workspace/startup/synthetic benchmark PASS; IIS Install PASS, Activate FAIL; actual SQL and downstream update/rollback NOT_RUN. [CI run](https://github.com/comboci/GWD/actions/runs/46861016217).
- V309 patch-generator synthetic dry-run and exact-byte application PASS; 14 source guards PASS on assembled fragments only. Exact checkout application, Windows build and smoke NOT_RUN. Real isolated SQL/IIS execution BLOCKED in this environment. No claim of production readiness or real timing improvement.
- Existing specialized target settings are not persisted to generic profiles. A trusted clean Git checkout or independently verified prepared package is required. Unsupported manifests or changed recipe require a new adapter revision.
- No Commit, Push, Merge, actual deployment, NSPOffice/Portfolio source changes, or production mutation performed.
