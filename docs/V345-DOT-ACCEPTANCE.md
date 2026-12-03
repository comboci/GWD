# GWD V345 — Dot acceptance handoff

Status: CANDIDATE_NOT_ACCEPTED. Parent a831dc1b81e7d3ca8b533ff3558e179bf0c2c09a.
Do not deploy to production or claim acceptance before Windows tests. Build Release from exact main HEAD; report SHA and version. Do not edit source in this acceptance mission.

Baseline application commits: NSPOffice 9d5e6e94b11f24f7f3fea62feac93eaec4b5de7d; NSP-Portfolio-Builder f4fe846fb246cca59d1c1af32aa66f8119a37015.

1. Restore and build all GWD projects on Windows; execute verify-v345-performance.cjs and existing regression guards, --v345-performance, --workspace-sync, --workspace-benchmark, --fast-artifact-plan, --full-redeploy-recovery, --project-contract-routing, --portfolio-deployment. Record failures unmodified.
2. On disposable isolated checkout/test IIS only, compare V344 and V345 cold/warm/no-change/backend/frontend/lockfile-change runs at same app SHA, SDK, Node/npm, package cache, disk and Debug/Release configuration. Measure Direct Checkout Build OFF and ON separately. Remove a disposable build output; verify MSBuild regenerates it. Modify equal-length file with identical mtime and test during-build input changes.
3. For NSPOffice use pinned Node 22.23.5/npm 10.9.9 from application manifest; confirm one actual npm owner and restore configuration. Count npm ci, npm ls, dotnet restore/build/publish invocations. Do not infer independence from filenames.
4. Test isolated IIS full and fast, both backup options OFF/ON. Verify safe refusal before STOP if recovery or persistent data requires explicit backup. Preserve backups, rollback files, active payload and unique data. Compare health, active API/UI version/hash, and rollback.
5. Check GUI SUCCESS and responsiveness before cleanup starts, and CLI exit/result before worker. Test eligible local report expiry (2/3/7 days), consumed staging, Portfolio ZIP/snapshot, unknown content, reparse point, active operation lease, cancelled/restarted worker, unresolved recovery marker. Confirm actual deleted file/dir counts, logical bytes and observed disk delta separately; no automatic deletion of backups, protected outputs or unknown prior releases.
6. Portfolio test first and warm exact committed workspace, changed/missing/extra bytes fallback, validate package/HTTP/SQLite/SQL contract. Protect real SQL/IIS systems; use disposable fixtures only. 
7. Return PASS/FAIL/BLOCKED/NOT_RUN per case, real timings per phase and operation-to-SUCCESS, cleanup time separate, command exit codes/redacted logs. V298 historical numbers are context, not a V344 benchmark.

Known limits: stable workspace final verification scans remain mandatory; existing unowned legacy workspace is preserved and a new scoped one may require cold build. Direct Checkout writes generated outputs and rejects unexplained input changes. Fast artifact retains other eligibility and live proof requirements. Backup ON may still involve distinct legacy/recovery copies. Automatic cleanup covers qualified current staging, local reports, and Portfolio temporary source only; displaced releases/unknown historical artifacts remain for explicit review. Instrumentation is partial, not complete per-phase physical I/O. Windows build, IIS, SQL, measured real performance and real cleanup are not verified in the authoring environment.

Integration: preserve previous V345 candidate f138f3f297fdea67efe336f97dd45e322ed75c56 in history. This revision extends it; keep the V298 historical numbers only as context. Do not equate static guards with Windows runtime acceptance.
