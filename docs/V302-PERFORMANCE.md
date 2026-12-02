# V302 — shared source fingerprint inventory and reads
Baseline V301 main 2c0f32fcbbf2ea5bd3efd71af01d043b9bd8c694. No comparable Windows timing for V300/V301 has been supplied.

## Delivered
- Each smart-state computation starts with one fresh pruned source inventory; frontend roots, per-root files, backend inputs and version discovery use it. A final names-only recheck rejects observed additions/deletions/renames/links. The existing four full workspace SHA256 passes, source provenance and workspace lease remain unchanged.
- The five V3 groups (frontend, frontend dependencies, backend, migration, backend dependencies) keep their previous relative path + newline + file-byte stream and case-insensitive stable ordering. Each distinct input normally opens once and feeds all required digest groups. Nested frontend duplicate memberships or case-comparer ties use independent ordered reads to preserve the legacy stream. Missing/linked files fail closed, not silently omitted.
- Existing published API/frontend payload hashing, schema 3, dependency eligibility, source version interpretation, activation, IIS/HTTP/SQL/backup/rollback gates remain. No Git-only evidence, digest cache, speculative workspace changes or build/restore bypass introduced.
- Diagnostic lines record inventory size/time, group memberships, file reads, bytes read, fallback flag and final inventory recheck time. Counts are actual reads within grouped hashing, not total deployment I/O.
- Tests compare grouped and independent SHA256 including duplicates, empty groups, same-size same-timestamp mutation, missing input and production root/nested frontend grouping.

## Verification and next gate
Run existing source contracts including V300/V301/V302, isolated workspace smoke tests and Windows Release build. Benchmark on the same host/workspace and profile as V298; capture Stable workspace sync, Final fingerprint scan, [FINGERPRINT] counters, build and total. Test first build and unchanged repeat, plus frontend-only/backend-only changes. No time reduction is claimed before measured evidence; target <=5 min for verified unchanged Fast repeat remains.
The inventory recheck is not an atomic filesystem snapshot or proof against arbitrary out-of-band writers. No Windows runtime/build/IIS/SQL test was executed in this editing session. Git speculative inventory and any removal of mandatory content verification remain future gated work.
