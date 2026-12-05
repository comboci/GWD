# GWD V351.0.0 — incremental build candidate

- Retain V350 profile/diagnostic/history fixes and native MSBuild timings.
- For standard direct Compile Only and Folder Publish, request `-p:GwdIncrementalBuild=true`. This is an opt-in project contract; unsupported projects keep native SDK behavior. GWD does not bypass arbitrary frontend targets, suppress SDK restore, force a clean, or copy an unverified build to IIS.
- Companion NSPOffice main commit `c16677f116689c336750ab68cd56a807b13a9f71` (V897.0.0 remains unchanged) implements locked-input/dependency/output fingerprint validation, reuse of valid TypeScript build information, and fresh Content registration before ResolveProjectStaticWebAssets. Existing strict/CI build remains available.
- No IIS, database, backup, or Fast/isolated publish contract changes.
- Baseline from V350 failed Compile Only: 326.3 s; BuildClientApp 280.041 s; npm reinstall of 192 packages; obsolete hashed Vite asset in MSBuild. These are observed times, not a new performance result.
- Windows acceptance pending: Pull BOTH repos, run the first Compile Only to establish receipts, run again without source changes, then with backend-only and frontend-only changes. Confirm SKIPPED/REQUIRED reasons, no obsolete asset failure, full successful build, and Folder Publish output. Measure fingerprints, npm, TS, Vite and SDK timings separately. No speed claim until measured.

Status: source candidate, not a verified Windows release.
