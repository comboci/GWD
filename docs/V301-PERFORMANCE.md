# V301 — deployment performance, phase 2
Baseline: V300 main 9cbd79014a607a6446bc002eeda4a76df9235226. No measured V300 benchmark has been supplied yet.
 
## Delivered
- All four full SHA256 workspace inventory passes remain authoritative; same-size/same-timestamp changes, missing or extra inputs, source mutations and mismatches still block publish. The V300 archive exclusions remain.
- Reuse one 128 KiB rented scratch buffer and resettable SHA256 state per inventory pass instead of renting, clearing and returning a buffer for every file. Clear once on completion/failure. Aggregate fingerprint hashing reuses its 64 KiB buffer without changing the digest byte stream.
- Ordinary unchanged and successfully verified files emit one sample log each, plus exact summary counts. Every addition, update, removal and mismatch remains individually logged. The verified manifest retains every file/hash; existing first-unchanged fault-injection callbacks still work.
- Sync and comparison progress is throttled to 250 ms, with start and exact final counts. Inventory scans retain the existing two-second heartbeat.
- Each scan logs exact bytes actually read and elapsed milliseconds, with additional copy/remove and comparison timing. No timing improvement is claimed without comparable Windows measurements.
- Added deterministic large-repeat, byte-count, terminal-progress and aggregate-digest tests; existing source/workspace mutation and cancellation tests remain.

## Acceptance and next gates
1. Run existing source verifiers including V297/V300 and V301, then isolated workspace smoke tests and a Windows Release build.
2. Run an unchanged repeat on the same host/workspace and profile as V298; save diagnostic bundle and compare each scan count/bytes/elapsed, Stable workspace sync (527666 ms baseline), final fingerprint (48744 ms), build and total (1106 s). Also measure changed backend and frontend runs separately.
3. No Git-only proof, metadata-only skip, speculative workspace mutation, dependency bypass, artifact-reuse policy change, or change to HTTP/IIS/SQL/rollback gates in V301. Git snapshot and redundant-scan removal remain gated on measured evidence and equivalence testing.
4. Goal remains verified unchanged Fast repeat <= 5 minutes, not an observed result. Windows build, runtime, IIS/SQL and timings NOT_RUN in this editing session.
