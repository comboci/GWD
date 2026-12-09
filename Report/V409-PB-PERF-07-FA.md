# PB-PERF-07 — GWD V409 — Portfolio Build / Publish performance

Baseline 5f70f89ca726943c438c42a12bf50ddd152ae986; source checkpoint 42e4c1678a5026a3d10ae6a40e886fb2bdb79620; Portfolio candidate 2a120b39adef1975e3c1da381ebf3d22fe4a490b. SOURCE_IMPLEMENTED / NATIVE_ACCEPTANCE_PENDING.

## Historical evidence

Archive GWD-Diagnostic-Bundle-20261208-134435.zip, history/3dcf4d0815aac0d601d8.jsonl, iis-attempts/c47c614ab9db4dbbb8503841189470f3.json and iis-attempts/5ad691a95804450da140ed343671b102.json. Both V402 Full IIS Deploy, same named local site, backup/recovery OFF, distinct server versions and non-identical build inputs.

| Observed seconds | 0.4.6 | 0.4.7 |
| --- | ---: | ---: |
| Attempt wall | 43.689613 | 97.704056 |
| BUILD journal | 18.049292 | 36.217413 |
| Csc task (1 each) | 8.353 | 22.791 |
| RestoreTask (1 each) | 2.731 | 3.453 |
| PREFLIGHT aggregate | 1.864909 | 11.107483 |
| Second preflight end to STOP start | 7.209266 | 24.274505 |
| STOP | 2.290306 | 5.675710 |
| FILE_DEPLOY | 5.396346 | 10.460509 |
| CONFIGURE | 1.610165 | 1.598172 |
| START | 1.568966 | 1.636020 |
| HEALTH | 2.481124 | 3.073277 |

Compiler and restore task durations are within Build, not additive. Wall delta 54.014443 s; BUILD delta 18.168121 s, outside BUILD delta 35.846322 s. Exact reason for the old gap and compiler re-execution NOT_ESTABLISHED. Command logs code-quality/ef1ae3f59887434aa6251537710fc726/51787e61a0b44bc5b482af70b019fc65.log and code-quality/4c1d040e028c4323a612a6a7dc8b6bab/077c8a7ef21e41b09d9b9795ac4bfd6c.log report one native publish with SDK 11.0.100 and one Csc task each. Other version .4.5 RestoreTask 27.367 s; .4.4 0.978 s; no reason for variable restore established. Not a controlled benchmark. Both completed records have HTTP/API/FRONTEND=NOT_VERIFIED and ASSEMBLY_DISK=HOSTED_MATCH, live revision not asserted.

## Source decisions

Current native Full IIS path already performs one dotnet publish with native restore and no unconditional clean. Do not introduce no-restore/no-build or assume that a single Csc is unnecessary. Portfolio editor uses linked content and real embedded scripts/SQL resources; retain native C# invalidation. Portfolio changes select stable documented .NET 10 and exclude diagnostic default item roots, preserving all explicit items. First SDK/project change can legitimately require restore/compile.

Current V408 planning repeatedly calls MinimalProtected: per unprotected candidate, Resolve literal destination, normalize each fixed conventional/custom protection directory, then resolve destination again. Fourteen conventional names (seven direct, seven wwwroot children) plus configured names. V409 validates all fixed names once per planning scope (identical names deduplicated; case-distinct names each checked). Resolve each incoming/retirement candidate anew with the same DeploymentPathSafety.RelativeFile and Contains rules; retain extension and configured database-file protection. No cached target bytes, authority, timestamps or path validation across mutations. Before the stopped transfer journal, construct a new scope, validate fresh destination and protected status for every incoming entry. Actual retirement and rollback retain original full checks. No change in hashes/ownership/approval, capacity, STOP/pool and lease checks, temp flush/atomic replacement/readback, final verification, recovery, database or backup policies. If a candidate or protection path has a reparse point/escape, reject. Eager validation can fail earlier on invalid configured protection paths; that is intentional.

Transfer plan records PROTECTED_PATH_POLICY timing and fixed directory resolution count plus fresh destination check count. V402 archived Portfolio does not include that detail; no precise measured saving claimed. For a hypothetical 100 ordinary candidates and 14 fixed directories, fixed directory resolutions change from 1400 to 14 in planning (not total path or filesystem operation count; revalidation at STOP separate). No optimization by skipping file bytes.

## Validation

34 exact source/whole-tree checks PASS against the candidate, including unchanged persistent extension logic, original hash calls, native mutation and final methods, scope after STOP, unchanged database/recovery/path/IIS/toolchain code, correct V409 and fixture linkage. 872 original blobs unchanged at source checkpoint. Added portable MinimalPlanningPathsTests for duplicates/case spelling, protected and unrelated prefixes, nested paths, absolute/relative escape, invalid policy, fresh phase, late reparse point where supported. .NET SDK not present in the execution environment; C# fixture, complete build and real Windows behavior NOT_RUN. Portfolio source checks separately recorded. No DB, IIS or deployment operations, no workflow dispatch.

## Owner acceptance

Use stable isolated checkout/target (never operational DB); keep native bin/obj between warm runs. Measure with exact fixed HEAD, SDK, profile, source path, cache and protections. Run tests/IisSafety.Tests before Windows acceptance. Compare V408/V409 plan byte counts and elapsed phases, inspect new protection counters, PRE_TRANSFER and final byte verification. Ensure equal valid transfer decisions and outputs; inject invalid protected/linked paths in disposable fixture, protected SQLite/config files, concurrent destination drift, lost ownership and interrupted copy; require fail-closed behavior and retained data. Test new initial target, existing target, retry/rollback separately. Compare HTTP/runtime evidence separately; no speed claim before measured acceptance.
