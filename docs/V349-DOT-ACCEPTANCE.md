# GWD V349 — owner / Dot verification handoff

Candidate, not accepted. Source correction commit: `56c3465dd69df7b7a639fef438fb65959653acc9`. Fetch the exact latest main HEAD and record it; do not infer acceptance from the version label. See `Report/Project-Evolution-V349.json` for all prior tasks and outstanding scope.

## Operating constraints

- This document is a test plan, not evidence that tests passed. No source edits, automatic deployment, SQL changes, real-server cleanup, or production mutation are authorized by this handoff. Execute only after owner authorization. Use a disposable IIS/SQL fixture or an isolated test machine for all mutation and failure tests; never use the live NSPOffice target. Keep independent backup and recovery evidence.
- Build the GWD Windows Release candidate first. Record SDK, configuration, source SHA, build exit code, and every error/warning. Stop on compiler failure. Do not repair source as part of the test run.
- Inspect historical static guard contracts before relying on them: several still match retired PublishAsync/activation method text. Run V349 guards explicitly (not automatically by this document); report guard failure separately from build/runtime failure.

## Acceptance matrix

| ID | Owner-authorized isolated check | Required evidence |
|---|---|---|
| A01 | Modern .NET Compile Only: Debug/Release, project from ZIP without .git, cold and warm runs | Exactly one top-level dotnet build, correct exit code, no GWD publish/IIS/SQL deployment, normal project-owned targets retained |
| A02 | Existing saved IIS target: Next, Auto Deploy navigation, read-only recheck | Correct site/pool/path/binding; no false ready; no repeated unnecessary background polling; missing or changed target blocks |
| A03 | SQL Database Utility: valid catalog, missing catalog, invalid credentials | Accurate advisory result; compile is independent; no background creation/reset/move; explicit SQL mutation tested only on isolated fixture with separate approval |
| A04 | IIS Utility; saved Existing and By name profiles; first-install workflow separately | Repeat deployment retains existing binding/pool/path; new site still requires explicit first-install permission; no production Clean IIS |
| A05 | Prerequisite Utility, SDK change, cold/warm, Offline Only | No repeated installer inventory in ordinary saved-modern flow; real dependency restore retained |
| A06 | Extracted ZIP/no .git, no Git executable | GWD runs without Git or PR checks; app-owned versions not fabricated |
| A07 | All optional protections OFF by default and explicit ON separately | No optional backup/rollback/cleanup/health probes when OFF; no false recovery for read-only rejection; actual recovery evidence retained |
| A08 | Existing dedicated test site, known receipt, unknown receipt, declined/approved collision, locked file, isolated interrupted transfer | Pre-build warning or strict ownership rejection; no overwrite without actual approval; protected/unmatched data untouched; existing IIS configuration retained; GUID marker matched to pending/inherited journal; foreign marker blocks; successful completion clears only its owned marker |
| A09 | Full Publish with stale generated Static Web Assets and equivalent Visual Studio/MSBuild cold/warm runs | First publish and possible bounded recovery separately recorded, actual command counts and seconds; prepared publish copies with zero compiler invocations; no deletion outside selected generated SDK metadata; required project npm targets retained |

## Report

For every scenario return PASS, FAIL, BLOCKED or NOT_RUN; exact HEAD, log excerpts, elapsed milliseconds, top-level build/publish/npm invocation counts, failure phase, mutation status, and whether prior recovery evidence exists. Distinguish application-owned npm execution from GWD top-level commands. Do not claim a time saving before actual measurement.

Current open source/acceptance tasks: V348-AUDIT-01, V349-COMP-01, V349-PERF-01, V349-DEP-01, V349-UX-02. Historical scope and cross-technology acceptance remain open as recorded. No production deployment until owner review.
