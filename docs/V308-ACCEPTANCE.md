# V308 — performance audit and acceptance gate
Baseline V307 main 349ed5b25c293bdb71f380cae607b25e34524847. No owner-machine V300–V307 comparable benchmark has been supplied.

## Observed V307 evidence
- Windows CI run 46860077364, job 143386737220: Release solution build succeeded with 0 warnings and 0 errors; project workflow, Fast artifact plan and V300–V307 static guards passed.
- The newly enabled Workspace smoke failed at line 73: "Discovery chooses actual API rather than a copied archive project". The fixture compared a Path.Combine result containing slash-delimited segments with a directory-enumerated Windows path. V308 compares normalized full paths case-insensitively and normalizes independent fingerprint fixture paths. No discovery assertion is removed or bypassed. Runtime confirmation pending.
- The separate isolated Portfolio IIS job was in progress when inspected. V305/306's earlier IIS keyword failure is handled by V307; don't infer acceptance from the successful compiler.

## V308 changes
- Negative dependency probe results and OfflinePackageValidation failures now report FAILED, not DONE, even when returned without throwing. Preserve success, nonzero process failure, skipped behavior and existing redaction.
- Fast ineligibility is logged with individual actual blockers; absence of verified app-owned UI version/dependency readiness is logged when refusing to retain the baseline. Do not fabricate the marker, relax backup/rollback, or remove any existing verification.
- CI runs startup, workspace and additional Fast eligibility guards, and records a synthetic workspace-only benchmark JSON: 1,960 included 4 KiB files and 5,599 generated archive files in the exact V298 count split. Cold, unchanged repeat, completed prefetch and same-size/same-timestamp changed-input cases assert counts, zero mismatches, excluded archives and expected SHA256 bytes. Prefetch time is separate and also included in serial total. This is NOT a speed measurement of NSPOffice or the owner's computer.

## Owner-machine benchmark (not executed)
Use same Windows machine, NSPOffice source version, stable workspace, repository/cache, IIS target, DB, data safety settings and profile as far as practical. Do not clear caches or disable backup/rollback to manufacture a fast result. Use a disposable staging/test target or owner-approved maintenance operation; no production action by this change.

| Case | Expected outcome |
|---|---|
| First Fast IIS Update, Offline Only, verified dependencies and app-owned version evidence | Full fallback establishes verified baseline; actual frontend/backend build allowed |
| Second identical Fast, same profile/source/toolchain | VERIFIED_ARTIFACT_REUSE only when live strict API/UI and cached staged payload evidence pass; otherwise record exact fallback reason |
| Backend-only edit | Full fallback, no stale binary |
| Frontend-only edit | Full fallback unless explicit independence contract and same-version scope are proven; verify output and API identity |
| Source change during preparation / corrupted cached artifact | Refuse unsafe reuse; normal full path or block; no activation of mismatched payload |
| Hybrid with backup or rollback off | Fast reuse ineligible, measure full path separately |
| Portfolio prepared HTTP install/update/rollback | Separate dedicated HTTP workflow; no generic deployment, no change to unrelated IIS sites |

Record from Build Performance (Copy Report), complete diagnostic bundle and elapsed timer: selected/effective mode; dependency policy; source version/commit; workspace initial/existing/final SHA256 bytes and times; prefetch capture/age/adoption; grouped fingerprint reads/bytes/time; offline npm validation, npm ls, repair, frontend build, Restore, publish, staging, backup, IIS, health, overall deployment duration and final result. Include whether app actually emits gwd-ui-version.json and matching live API version.

Historical V298 measured baseline: total 1,106 s (18:26), build pipeline 965.249 s, workspace sync 527.666 s, dotnet publish 205.233 s, frontend build 108.728 s, final fingerprint 48.744 s, frontend dependency check 23.024 s, restore 20.672 s. V300 expected file count reduction 7,559 to 1,960 from archive exclusions; actual host timing is still unknown. Target <=300 s is only for a verified unchanged Fast repeat; changed source and Hybrid/full fallback are distinct tests. Do not report the target as achieved until actual comparable evidence is available.

## Release gate
V308 source candidate is not final accepted release until Windows compile, regressions and isolated IIS outcomes are known. Owner SQL/IIS, actual source benchmark, real application version contract and real unchanged Fast repeat remain NOT_RUN here. No server, database or production data was touched. No persistent Git-only or timestamp-only proof is introduced.
