# GWD V363 Compile Only — source candidate

This is not Windows acceptance. V362 Publish Only was source-complete at
`b06cb83aaa924df47f99bf712216b1baa510d16e`; its execution acceptance remains
separate. No compile, build, publish, tests, or deployment were executed by
the source author in this workspace.

## CMP-AUD-01: independent entry

GUI and explicit CLI enter `CompileOnlyAsync`. GUI routes both the Source and
Review actions away from the Deploy pipeline, skips the deployment-profile
save gate, and writes no Deployment History attempt for Compile Only. The
Deploy entry independently rejects Compile Only. Web SDK builds use
`dotnet build`; classic Web Application projects use MSBuild Build and both
force `DeployOnBuild=false`. ASP.NET Web Site precompiles without a package
destination; npm projects run the declared build; plain static HTML checks
its entry and distinctly reports validation without calling a compiler.
Existing Publish and deployment paths remain separate. The compiled project
is trusted source: its own arbitrary build targets/scripts are not sandboxed.

Operator acceptance: in an authorized Windows fixture, cover GUI and CLI
with Web SDK, classic Web Application with DeployOnBuild set true, Web Site,
npm and static HTML projects. Inspect native command counts, absence of
publish/deploy output and history writes, absence of IIS/SQL/HTTP probes,
and distinct static validation status. Preserve existing source and caches;
verify deployment/publish actions from their existing modes separately.

## CMP-AUD-02: explicit native entry

The Source page accepts an explicit in-source C#/VB/F# SDK or classic project,
`.sln` / `.slnx`, `package.json`, or `index.html`. This choice is transient,
distinct from the startup project in a deployment profile. An SDK-only
solution uses dotnet; a solution containing classic projects uses MSBuild.
Unrecognized, out-of-root or missing solution members fail explicitly; choose
a supported project directly. A folder-only compile reuses technology discovery
when no explicit entry is selected. CLI: `compile --source <folder>
[--startup-project <absolute-entry>]`.

Add operator fixtures for a solution folder, a mixed solution, SDK library,
missing solution member, Node declaration without scripts.build and changed
source after selection. Confirm the selected build entry rather than the
previous deployment startup project is passed to the tool.

## CMP-AUD-03: toolchains and restore policy

Compile preflight shares the Publish toolchain reader (global.json, literal
framework/runtime/platform, npm engines/devEngines and lockfile metadata).
It reports literal evidence, not resolved project properties. SDK, npm and
MSBuild retain authority over their project graphs and evaluation; exact npm
pins are checked without installing tooling. Native/Neutral is the default
for new preferences. Explicit Online leaves native NuGet configuration
intact; Hybrid uses the configured local package cache while keeping native
feeds and mappings. Explicit Offline Only requires a prepared local feed and
restricts native NuGet and npm dependency fetching; it is not an OS-level
network sandbox for arbitrary project scripts. No NuGet.Config is edited.
CLI also accepts `--platform` for MSBuild/SDK builds; omitted settings retain
the native defaults. Use an isolated project with a required non-default feed,
SDK roll-forward, mismatched Node pin, and missing offline feed for acceptance.

## CMP-AUD-04: no second deployment preflight

An explicitly chosen compile entry can dispatch without deployment source
preview or a second inspection from the Review page. Automatic source
discovery still runs for a folder-only selection. Source watcher changes
invalidate the status on the Source page, and the previous result is
keyed by source/entry/configuration/dependency policy. No previous result
suppresses the next invocation. A shared checkout lock and native
incremental caches remain in place. Navigation and watcher behavior
need Windows acceptance.

## CMP-AUD-05: native graph and cache boundaries

A normal SDK build still runs for every request. Neither the last GUI result
nor a timestamp-only GWD fingerprint can skip it. The CLI does not inject
`--no-restore`, Rebuild, or cache deletion. Ambient GWD prepared/skip and
NoBuild/NoRestore overrides are cleared for this entry; declared project
targets still apply. The actual dependency graph and compiler task counts
are Windows acceptance evidence, not inferred from source.

A particularly important unresolved acceptance case is a source edit with
its original timestamp restored. Native MSBuild's behavior depends on the
target, and this candidate does not introduce a second build graph or an
expensive tree hash to claim correctness. Test a new marker in an assembly for
same-timestamp edits, removed/renamed files, props/targets, references and
package changes; verify the artifact before approving the incremental behavior.

## CMP-AUD-06: project-owned frontend

Compile Only does not run separate npm install, TypeScript or Vite for SDK
projects. It offers the existing incremental property only when the selected
project explicitly declares it in project XML or in a Condition; imported
or unknown contracts do not authorize a GWD skip decision. A standalone
npm entry calls its own scripts.build once. The compile preflight no longer
treats a repository-root package.json as a requirement of a nested unrelated
SDK project. NSPOffice source and its evolving optimization work were not
modified. Pin its exact candidate SHA and project flags in the Windows
comparison.

## CMP-AUD-07: interruption and checkout ownership

A compiler invocation creates a durable checkout recovery marker while
holding the existing exclusive checkout lease. Only a normally returned
process result removes it; interruption, timeout or unknown wait outcome
preserves the marker and all native outputs/caches. A later direct checkout
operation encountering the marker refuses to proceed. Compile also refuses
an unresolved Publish Only marker. CLI supports Ctrl+C and
`--timeout-minutes 1..180` (default 30). Cancellation before starting the
compiler can report CANCELLED; after start, best-effort process-tree kill
is not sufficient to claim proven termination, so the outcome is
RECOVERY_REQUIRED when completion cannot be proved. The operator must verify
all relevant processes are gone and native outputs are valid before clearing
an exact marker; there is no automated recovery, retry or broad deletion.

## CMP-AUD-08: Compile Only Workspace and telemetry

Open **Project → Compile Only Workspace**. It uses a transient selection
with native policy and Release defaults, explicit source/project/solution,
optional Framework/Runtime/Platform, timeout, cancellation, live log and
separate Error/Warning tabs. The output button activates only if a real
compiler output in the selected source was observed and verified. Log
previews are bounded, with the original lines still in Current Log.
The GUI and JSON report direct invocation wall time separately from the
native MSBuild summary; unknown child timing is NOT_OBSERVED. No timing
is inferred from mere presence of an output.

## CMP-AUD-09: operator acceptance matrix

Candidate status: **IMPLEMENTED_PENDING_VALIDATION**. Use detached clean
test checkouts, pin the exact GWD and product SHAs, and record Windows/VS,
SDK, Node/npm, native configuration, dependency policy, storage, and cache
identity. Compare Compile Only, Native CLI Build and Visual Studio Build;
do not include Publish in Build elapsed time. Run the same fixtures for
NSPOffice and at least one other product; no operational services or data.

| Scenario | Evidence required | Result |
|---|---|---|
| Cold, warm, unchanged | Artifact identity, repeated wall-time samples and median; include exact invocations, Csc, Restore, npm ci, tsc, Vite | NOT_RUN |
| Backend edit including original timestamp | Actual assembly contains new marker; changed versus untouched graph nodes | NOT_RUN |
| Frontend edit | Correct output bytes and page references; count project-owned npm/tsc/Vite | NOT_RUN |
| Packages, references, props/targets | Required feed and lock honored; updated native graph and artifact verified | NOT_RUN |
| Delete and rename | Retired artifact content and references absent, changed payload present | NOT_RUN |
| Compiler failure | Real exit code, diagnostics, no retry and no deploy/publish I/O | NOT_RUN |
| Cancel/timeout/abrupt termination | Process-tree evidence, isolated recovery marker and no cache clearing; same checkout conflict with Publish Only | NOT_RUN |
| GUI and CLI entry points | SDK and mixed solutions, SDK library, classic Web, ASP.NET Web Site, npm, HTML validation | NOT_RUN |
| Other GWD modes | Publish Only / Publish Folder, Prepared/Direct/Fast/Full workflows and utility regression, with disposable targets only | NOT_RUN |

For every operation preserve timestamps and raw logs, differentiate direct GWD
invocations from native child processes, and record missing metrics as
NOT_OBSERVED. Do not silently drop a failing conditional or retained-cache
fixture. No performance number or ACCEPTED status is claimed.
