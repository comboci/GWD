# V345 — operational acceptance and remaining engineering

Candidate, partial implementation; NOT ACCEPTED. Baseline a831dc1b81e7d3ca8b533ff3558e179bf0c2c09a.

1. Fetch main, record exact HEAD, build Release and Debug on isolated Windows with .NET 10, pinned SDK/Node/npm. Run CI/source guards and smoke tests; no production IIS/SQL changes.
2. Compare same commit/configuration/cache state/SSD in VS and GWD: cold, warm backend edit, unchanged, missing output, same-size/timestamp change, deletion, tampered workspace, concurrent source modification. NSPOffice first, Portfolio second. Separate Build from Publish, measure Fast Local Test, Fast IIS Update, Full IIS Deploy and total until SUCCESS.
3. Test Stable Workspace and Direct Checkout modes, Debug/Release, actual compiler invocation, output loss, toolchain/lockfile changes, source and cache protection, saved profile migration.
4. Test GUI/CLI Backup OFF and ON, persistent-data and recovery policy gates before any IIS mutation, exact reusable artifact with backup OFF, rollback and health failure. Count every application/SQL backup and disclose overlap. Do not delete historical backups.
5. Test post-success cleanup on isolated fixtures: pending/running/completed/skipped/failed, modal success dialog, cancel/new build, process exit/restart, worker lease, stale/incomplete recovery markers, reparse points, unexpected files and active IIS paths. Measure actual files/directories and logical bytes removed, time until SUCCESS vs cleanup. Verify retained Fast Reuse, backups, user source, database, active runtime and packages stay unchanged. Local report retention: 2/3/7 days.
6. Remaining engineering is listed in Report/Project-Evolution-V345.json. Do not label Accepted before all mission requirements and operational tests pass. No speculative benchmark or forced main update.
