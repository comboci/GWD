# GWD V291 — UI refinement and dependency management

Baseline: main 383e3e1b76c256abaa0b57f8ba28d18033c80e54. Changes are applied directly to main per owner instruction; no new branch.

- A horizontal resizable status panel contains current activity, resource usage and notifications. The main command buttons remain outside the splitter. Height is stored in existing deployment state in logical pixels; previous settings load with a default.
- Sidebar, work area, dashboard cards and footer have separate light blue/gray surfaces and preserve the high-contrast fallback.
- Project Source retains profile actions, source/identity, build mode, conditional prepared publish, compact dependency summary and automatic source preflight. Existing repository/workspace persistence is reused through Settings.
- Dependencies menu and source shortcut share a modal center with dependency mode, selected source, paths, sync, test, status and cancellation. The menu entries for sync/test open the center with the corresponding control focused; the actual operation requires its explicit button click. Opening the center does not initiate a scan.
- Dependency discovery and package operations execute away from the UI context. Removed repeated recursive cache-size scans during synchronization; progress is indeterminate with operation state and log output. No change to deployment engine/rollback ordering.
- Source checks: run node tests/verify-v291-ui.cjs and the current source-contract verifiers. Historical V290 exact-lineage review remains tied to its historical SHA. Build, Windows DPI/drag behavior, offline dependency sync/test, IIS and runtime responsiveness remain NOT_RUN at authoring.
