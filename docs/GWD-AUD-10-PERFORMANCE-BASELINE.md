# GWD-AUD-10 — Performance baseline (source-only candidate)

Approved architecture audit: GWD-INDEPENDENT-ARCHITECTURE-AUDIT-01, 2026-12-03.
Baseline main: f5761e267ca483198af0f1bb0bfda6e81f339896. No behavior or default-mode changes in this stage.

## Historical evidence (not a new measurement)

Project Evolution V349 records 264.4 s failed dotnet publish + 260.7 s successful dotnet publish, 525.78 s pipeline, then a separate release-integrity ownership rejection. 525.1 / 525.78 = approximately 99.87% inside the two reported commands. The owner's approximately 120 s Visual Studio observation is not a matched benchmark. The exact executable/source SHA of the historical run is unverified. No new performance result is claimed.

## Collect after owner authorization only

- GUI: Log > Capture performance baseline (session only). Run one selected operation; Log > Copy last performance baseline. This observer is OFF by default and does not launch commands, scan source/cache, change Restore/Build/Publish arguments or mutate IIS/SQL. The existing operational code remains unchanged; selecting a deployment still invokes its existing behavior. Use only a disposable test fixture for deployment.
- CLI: add `--performance-baseline --output json` to existing publish or deploy commands. The result contains `data.performanceBaseline` on success or failure. Dry-run is excluded. No new build command is introduced.
- Existing Build Performance / Copy Report supplies the redacted logical command arguments, working directory, actual launched executable and wrapper/process-plus-output timing. Review locally before sharing; redaction is not a guarantee of absence of secrets. Baseline JSON deliberately contains allowlisted executable/command categories and requested option names, not arbitrary command lines, environment or connection strings.
- Phase times use monotonic elapsed time. The observed runner wall time is the union of invocation intervals, not their sum. Residual time is unclassified wall time, not measured CPU/management overhead. IIS stage observations are separate and may overlap phases. Failed launches do not count as launched processes. Captures include completed RunAsync calls only; child commands inside MSBuild/Exec, in-process SQL/HTTP and pre-existing independent background workers are not counted. GUI timing begins at the operation method entry (not initial source selection), may include confirmations, and completes before final dialogs where explicitly recorded. An early decline is NOT_COMPLETED.
- Effective MSBuild properties and child attribution still require separate evidence. Do not equate GWD top-level npm counts with nested npm ci, tsc or Vite counts. No automatic raw Binlog is generated in this stage.

## Matched measurement plan

Record exact checkout SHA, effective SDK/MSBuild/VS, Node/npm, configuration, target framework, RID, deployment kind, publish profile, working directory, restore feeds/package directory, environment, disk/CPU/antivirus context, output location and operation boundaries. Compare Visual Studio folder publish + same manual copy, raw CLI publish + same copy, and GWD on the same isolated machine. Compare cold, warm, no-change and controlled changes using equivalent snapshots. Use at least five runs per primary comparison; report median and range, failures and command counts; do not hide failed attempts. Compare GWD Native/Neutral vs current Hybrid/Offline separately. Future Direct/Fast modes are not implemented yet.

Optional separate diagnostics, only after approval: capture the matched raw command with the single quoted argument `"-bl:publish.binlog;ProjectImports=None"`; obtain corresponding VS IDE logs. Examine evaluated Content/OriginalItemSpec, Restore, Csc/CoreCompile, BuildClientApp, Exec and Static Web Assets tasks using MSBuild Structured Log Viewer. An Exec duration includes its children; use independently captured process start/exit timestamps for npm ci, TypeScript and Vite. Never infer child durations from the parent. Binlogs may contain private paths, property values, environment and secrets even with ProjectImports=None; store locally under restricted access and review before any sharing. Do not upload raw logs automatically.

Acceptance remains NOT_RUN: one observed operation at a time; failed/cancelled/locked/overlapping work correctly reported; zero new probe or build invocations from diagnostics; compare observer OFF and ON separately; check JSON and clipboard output for secrets; distinguish command count, wall time, nested intervals and actual output correctness. Follow the remaining V349 acceptance matrix. No benchmark was executed by the development agent.
