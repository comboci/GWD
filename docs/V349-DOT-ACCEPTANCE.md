# GWD V349 — owner / Dot verification handoff

AUD-70 source review of main at `e41422633639823a394e6c065002eddb3d1ab64b`, including the two corrections below. The exact correction commit is recorded under GWD-AUD-70 in `Report/Project-Evolution-V349.json`. Record the exact tested HEAD on every result. Candidate V349.0.0 remains pending Windows acceptance.

## Source findings, 2026-12-04

| Mode or concern | Evidence from the reviewed source | Windows status |
|---|---|---|
| Compile Only | Modern GUI Compile and CLI compile reach RunStandardDotNetAsync with no output path. One top-level SDK build. Project targets can run their own tools. CLI defaults to Neutral. GUI uses its selected policy. | NOT_RUN |
| Direct | One standard SDK publish into StandardPublishTemp, then one read-only IIS virtual-directory inventory and controlled copy. The service uses finally to discard the owned staging directory, including after cancellation or error. | NOT_RUN |
| Fast | Both GUI Review/Auto and CLI deploy --mode fast select the same changed-only transfer. Length and byte comparison covers same-size and same-timestamp edits. NO_CHANGES counts zero eligible payload writes after a publish. Existing protected and destination-only files stay. | NOT_RUN |
| Prepared | The external folder is the copy source. Zero build/publish commands. The source review found that preview validated optional BUILD-METADATA.json while actual copy only inspected the hosting metadata. This stage shares the optional metadata check at transfer time. Missing optional metadata is supported. A declared non-PASS, unreadable or malformed file blocks payload writes. | NOT_RUN |
| Full and utilities | Full uses its dedicated preflight, activation and recovery coordinator. GUI and CLI scope cleanup around generated staging/retry/package paths. Manual setup and backup have separate entry points. The Fast help in the Source view now describes the implemented differential copy. | NOT_RUN |
| Performance and cache | OperationPerformanceBaseline records scoped phases and command observations. Native compilation keeps SDK intermediates. Each ordinary publish uses a fresh temporary output. There is no measured speed or downtime result. | NOT_RUN |

Code references: WizardForm.StandardFolderPublish.cs, WizardForm.SourceAndTarget.cs, WizardForm.Navigation.cs, WizardForm.CompileOnly.cs, WizardForm.cs, DeploymentManager.Cli/Program.cs and the StandardDotNet, StandardTransfer, PersistentData and TemporaryPublishCleanup partials of DeploymentService. The historical A01–A09 checks below remain open.

## Limits carried forward

- Fast does not skip the SDK publish across runs. Unchanged large files still incur comparison reads. A rename adds the new destination name and leaves the old one. Validate the freshly published artifact and the live overlay separately.
- Copy commits files individually. A lock, cancel or crash can leave a partly updated site. An interrupted per-file move can leave a temporary sibling in hosting. An existing web.config with a missing startup binary, deps or runtimeconfig can block the target identity check before Fast repairs drift. Record this as a blocked repair rather than a successful no-op.
- Handled Direct/Fast exits attempt scratch cleanup and report blocked cleanup. After process termination, the next operation may reclaim the recognized fixed scratch directory. Full tracks current-operation paths in memory. Abrupt termination, a locked/unsafe directory, or package creation outside that scope can leave files. No whole-disk zero-residue guarantee. Historical unknown folders, hosted data, selected output and explicit backups must be accounted for separately.
- Source/transfer review does not establish runtime health, independent binary equality, preservation of file-specific ACLs on a replaced file, or compatibility across adapters. The candidate and historical obligations remain open.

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

## AUD-70 acceptance supplement

Use the A01–A09 matrix above plus the checks below. Record one row per product, mode and scenario. Start with NSPOffice, the Portfolio application from a local folder/ZIP, and a static HTML project. Record the actual third fixture's identity. The historical register does not name a third repository. Exercise static, npm/browser and classic .NET Framework through their declared Compile/Full adapters. Record the expected rejection of unsupported ordinary modes separately from execution results.

| Scenario | Evidence required from the isolated Windows fixture | Status |
|---|---|---|
| GUI Review and Auto, CLI, each selected mode | Actual top-level command list and exit codes, effective dependency settings, exact target, observed IIS/SQL commands. Verify equivalent routing and rejection of unsupported profiles. | NOT_RUN |
| Direct then two Fast runs | Start from equivalent source and destination snapshots. Record files/bytes copied, unchanged and protected counts separately. An identical publish should produce NO_CHANGES, zero bytes written and unchanged hosted file times. | NOT_RUN |
| ZIP with fixed timestamps, equal-length edits, added/deleted/renamed assets, destination drift | Compare source artifact with an independent clean publish. Verify copy repairs eligible changed bytes. Verify unknown/old hosted names stay and all current HTML-to-chunk references resolve. Include a missing hosted entrypoint and record the actual rejection. | NOT_RUN |
| C# dependency, frontend, lockfile, release label, static font, content-included Markdown | Check assembly and frontend behavior, version, referenced assets and cache invalidation. Attribute child restore/npm/tsc/Vite work separately. Include stale Static Web Assets and a real compiler failure. | NOT_RUN |
| Prepared external folder through GUI and CLI | Exercise absent metadata, three PASS fields, malformed JSON, non-PASS, oversized metadata, package-only and incomplete markers. Revalidate after preview. Compare decisions, zero compiler calls, zero writes on invalid input and source preservation. | NOT_RUN |
| Protected data, backup policy, recovery and ACLs | Check data, DB/sidecars, keyring, environment settings and ACLs against the baseline. Compare Full backup OFF/ON, first install, rollback and existing recovery markers. | NOT_RUN |
| Success, failed publish, cancellation, locked DLL, GUI/CLI concurrency, process interruption | Record publish/transfer/cleanup phases and on-disk observations independently. After a handled exit expect no retained GWD payload or an explicit blocked cleanup. After interruption inventory temp files before and after the next operation. Retry with a fresh publish. | NOT_RUN |

Compare VS Folder Publish + manual copy, raw CLI + equivalent copy, GWD Direct, Fast and Full with equal source, machine, SDK, profile properties, dependency policy and initial target. Separate cold, warm and immediate unchanged runs. Rotate order, initially five repetitions per comparison, report sample size, median, range, failures, bytes and downtime. Separate publish, transfer and end-to-end wall time. Use Compile and Prepared as command-count controls. Collect optional binlogs only in separate diagnostic runs. No new default mode or performance claim until owner review.

Return one row per case: fixture and SHA, GWD SHA, mode/entry point, inputs, expected outcome, observed outcome and exit code, command counts, copy counts, remaining scratch, preserved data/ACLs, timing and redacted evidence. Use PASS, FAIL, BLOCKED or NOT_RUN. All runtime rows in this handoff are NOT_RUN.
