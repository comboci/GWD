# V297 — deployment startup stall fix

Observed V296: operation running, previous successful result, elapsed 00:00:00, last message [HISTORY] Deployment attempt recorded. Source inspection confirms the next awaited operation is CodeQualitySession.Start, which independently reads and hashes every source file, without per-file cancellation or progress; the elapsed timer starts only after it returns. This is the likely blocking stage, not proven by a live process dump.

- Start elapsed timer and publish in-progress status before profile/history/diagnostic initialization. Move profile save to worker.
- Code Quality starts with in-memory metadata only; no source tree scan and no initial disk writes/retention. It obtains a tagged hash of the mandatory workspace's already verified path/SHA256 inventory; absent evidence remains Unavailable. Store checkpoints and final report remain, retention moves to finalization for deferred collectors.
- Required workspace verification remains intact. Explicit phase progress and per-chunk cancellation checks are added. An OS-level blocked filesystem operation can still delay cancellation; no promise of instantaneous cancellation for such an operation.
- Review page describes actual V296 artifact-reuse conditions. Online or unchecked backup/rollback controls do not qualify for that experimental path, but must proceed to normal full publish rather than silently stall.
- General dependency default is Hybrid. Selecting Fast IIS Update in either Source or Review selects Offline Only; a manual Fast override does not overwrite the remembered ordinary preference. Existing explicitly saved ordinary preferences and imported profiles remain valid. Full fallback does not silently grant Internet access. Backup/rollback remain operator-controlled and mandatory for artifact reuse.
- During deployment, the footer bar reports only a measured current-stage item percentage (workspace sync/compare); unknown work uses marquee. The Review panel shows active stage, stage time, processed count when available, and time since last persisted log. It does not claim an estimated overall percentage.
- No changes to IIS mutation, database, HTTP, recovery or fast-artifact eligibility rules. Windows build and live timing are not verified in this source-only session.

Smoke command: dotnet run --project src/DeploymentManager.SmokeTests -c Release -- --deployment-startup. Source guards: node tests/verify-v297-startup.cjs.
