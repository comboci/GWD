# GWD-AUD-40 — Simplified standard Publish and copy (owner correction)

Supersedes the generation/receipt and single-current-retention designs in AUD-30 and AUD-30R. The owner explicitly requires no retained Publish output and a simple build from source.

## User operations

- Compile Only: unchanged shared single dotnet build, selected Debug/Release and dependency policy. SDK/MSBuild owns restore and incremental work.
- Direct IIS Publish: one standard dotnet publish (Native/Neutral by default), copy/overwrite allowed application files into the saved existing local dedicated IIS Single Folder, and delete the single private temporary Publish folder in finally, on success, failure or cancellation. No archive or retained retry payload. A later retry is a new operation with a new standard Publish. No auto retry.
- Prepared IIS Publish (copy only): same file copy engine against the explicitly selected prepared input; zero Build/Publish/Restore, no staging copy, never delete the user's input.
- Publish Folder (explicit output): require a new, explicit final folder chosen by the user; publish directly into it, with no additional GWD copy. Discard its owned failed output where safe. Do not silently overwrite/delete an earlier user-selected folder.
- Existing legacy Full/Fast/Prepared wizard routes are preserved until later mode integration. No default-mode change. New Direct and Prepared copy are explicit Project menu actions and CLI commands. Later AUD-50 must route modes consistently and reconcile legacy retention/recovery; AUD-60 must perform any delta comparison without a historical payload archive.

## Minimal checks, no extra build engine

The standard engine invokes one SDK command, with Native restore overrides absent. No routine clean, GWD frontend rebuild, forced static-web-asset metadata reset, hash inventory, generation receipt, latest pointer, full preflight, SQL, provisioning or automatic IIS stop/start/recycle. Project-owned targets may themselves run npm or other tasks.

Direct uses a single fixed GWD app-data StandardPublishTemp directory, with a small exclusive ownership lock outside it. Cleanup is restricted to that owned non-reparse tree; a crash remnant is cleared at the next Direct operation if safe. Unknown/locked/unsafe output is not silently removed; report OUTPUT_CLEANUP_BLOCKED. Only actual selected final destination and compiler caches remain by normal design. No removal of legacy StandardPublishOutputs folders whose identity has not been established, or explicit backups and user-owned data. This source change has not run any cleanup on a user's machine.

Copy takes the existing operation and physical destination leases, checks existing unresolved legacy markers, and uses one read-only AppCmd virtual-directory inventory to confirm the dedicated saved path, including local-volume aliases. A nonlocal/ambiguous inventory can block this first adapter. Basic ANCM startup identity is checked; existing server web.config/appsettings, configured data/keys, conventional persistent files and directories are preserved, and unknown destination files are not deleted. The operator confirms the destination (GUI) or supplies exact --confirm-target (CLI). No automatic IIS configuration changes or SQL commands.

Files are copied through a short-lived per-file temporary file then replaced; HTML entrypoint last. No full SHA256 or saved artifact manifest. A locked file or interrupted transfer reports FAILED/PARTIAL/CANCELLED, with separate Publish, Transfer and Cleanup status and Runtime NOT_VERIFIED. Copy is not a transaction and can leave mixed versions; no rollback/automatic restart is performed. A process kill or power loss can interrupt cleanup; no permanent guarantee of deletion while the OS denies access. No automatic purge of unknown hosted files or retirement of old assets. Full/legacy ownership metadata may need reconciliation in AUD-50. This is intentionally a scoped manual-copy-style operation for an existing dedicated test target.

## Entry points

GUI: Project > Direct IIS Publish from a ready modern source page with a saved unchanged existing target; Project > Prepared IIS Publish (copy only) for a saved Prepared selection. Publish Folder actions ask for a parent and create a new project-named final folder. Cancel Publish / Copy requests cancellation. Existing ComboBox modes are unchanged at this stage.

CLI examples (after owner authorization, not executed):
- compile --project "My Web App"
- publish-folder --project "My Web App" --destination "D:\Output\NewFolder"
- direct-publish --project "My Web App" --confirm-target "C:\inetpub\wwwroot\MyApp" --non-interactive
- prepared-copy --project "My Web App" --prepared-folder "D:\Output\Prepared" --confirm-target "C:\inetpub\wwwroot\MyApp" --non-interactive

Optional --performance-baseline --output json. Direct optional --dependency-mode; default Neutral. No persistent retry artifact. Prepared never deletes external input.

All checks above are source implementation and plan only. BUILD_NOT_RUN, TEST_NOT_RUN, IIS_NOT_RUN, SQL_NOT_RUN, TRANSFER_NOT_RUN, CLEANUP_NOT_RUN, BENCHMARK_NOT_RUN. No actual output deletion or deployment performed. Acceptance requires isolated owner-authorized Windows verification.
