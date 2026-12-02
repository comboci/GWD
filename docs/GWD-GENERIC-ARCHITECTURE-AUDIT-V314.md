# GWD Generic Deployment Architecture Correction — Phase A
Baseline: a599f1b421aff3507a0f5037a30f01917aa3b83a (V313). Owner specification: 13 requirements supplied 2026-12-02.

## Verified audit of active architectural paths
| Finding | Current source | Disposition |
|---|---|---|
| Router creates application-specific Form | Services/ProjectDeploymentRouter.cs, PortfolioHttpContractAdapter.cs, WizardForm.ContractRouting.cs | Replace with data-only technology capabilities and standard wizard; NOT yet removed |
| Separate Portfolio workflow and fixed names/paths/HTTP 5088 | PortfolioDeploymentForm.cs, Services/PortfolioDeployment.cs, PortfolioDeployment/*.ps1 | Preserve safety while extracting equivalent generic plan; NOT yet removed |
| Separate source builder | Services/PortfolioSourceBuilder.cs | Consolidate into verified generic build pipeline after parity |
| Generic source chooses first web project and any npm package | SourcePreviewInspector.cs, EnvironmentService.cs | Phase A replaces preview and final project selection; candidate selection in source stage |
| Generic frontend hardwired to ClientApp | Services/DeploymentService.cs | Phase A resolves associated npm build project or declared backend.project / frontend.root; same-source validation retained |
| Incomplete metadata inventory | SourcePreviewInspector.cs | Phase A bounded classified read-only inventory; no arbitrary script execution |
| Database discovery ignores SQL endpoint, duplicate keys and provider contradiction | Services/DatabaseContract.cs | Phase A populates nonsecret SQL endpoint; duplicate and contradictory evidence blocks |
| Named connection rewritten with admin-derived string; old NSPOffice aliases | Services/DeploymentService.cs, SqlServerService.cs, SqlConnectionStrategy.cs | Phase B separate admin vs runtime credentials; do not remove legacy compatibility without migration |
| Legacy NSPOffice defaults | Models/DeploymentProfile.cs, AppDataService.cs, WizardForm.cs | Phase B isolate legacy import defaults; remove implicit identity from generic project workflows |
| Repeated IIS/DB fields | UI/Pages/DeploymentSourceView.cs, WizardForm.SourceAndTarget.cs, PortfolioDeploymentForm.cs | Phase B move editing to relevant standard stages; profile remains authoritative |
| HTTP-only assumptions and fixed health path | DeploymentService.cs, IisDeploymentAttempt.cs, BackgroundHealthMonitor.cs, profile model | Phase B generic binding/protocol/auth and health contracts; do not silently enable HTTPS |
| Prepared publish assumes wwwroot, arbitrary primary binary | DeploymentService.ValidatePreparedPublish | Phase B validate actual hosting entry via web.config/runtimeconfig and static asset requirements |
| Specialized deployment uses separate backup/rollback and access policy | PortfolioDeployment scripts | Phase C equivalence for persistent data, ACL, initialization, release identity, rollback and health; no unsafe fallback |
| Dependency policy duplicated in dedicated form | PortfolioDeploymentForm.cs, BuildDependencyModes.cs, WizardForm.Dependencies.cs | Phase B one project policy. V313 contains Offline Only, Hybrid, Online; Neutral semantics not implemented in inspected baseline. Preserve these, define/qualify Neutral rather than silently remap it. |
| Generic engine supports only reviewed .NET/npm paths and remote safety blocks | DeploymentService.cs, RemoteDeploymentService.cs | Explicit unsupported capabilities; future provider registry keyed by technology, not application name. |

## Phase A implementation
- GenericSourceDiscovery: bounded file/path inventory by category, safe XML/JSON reads, no script execution, no secrets exposed. Recognized .NET Web csproj with literal framework or nearest Directory.Build.props. All candidates retained, explicit startup selection for ambiguity, authoritative schema-1 deployment.manifest.json backend.project.
- Standard Source preview and navigation use the same discovery. An npm package outside the associated startup tree is not automatically a frontend; explicit frontend.root with backend.project can establish a sibling association. The generic build revalidates the association and source evidence before mutating workspace.
- SQL endpoint from actual named config is adopted; no passwords are added to profile. Relative DB paths, administrative credential semantics, multi-provider app-owned initialization and advanced environment overrides still require later work.
- Build regression tests cover two unrelated layouts, root-level project, multi-startup selection, manifest traversal and SQL endpoint / conflict handling. CI registered. No claim of live acceptance.

## Acceptance gates still open
B: generic profile+contract settings; standard stage-only inputs, provider-aware runtime configuration, preserve dependency policies including defined Neutral; generic app-owned initialization and deployment contract, first-install path evidence and provider selection.
C: replace Portfolio-only adapter/form/scripts with shared pipeline without losing Windows auth, least privilege, health/identity, SQL/SQLite, backup/restore and rollback. Adopt portable manifest in application source, not a GWD hardcoded identity. Remove dedicated menu/route only after equivalence test.
D: real isolated IIS acceptance for Portfolio and at least one unrelated app, NSPOffice regression, fresh SQLite initialization, SQL least privilege, HTTP/HTTPS, persistent-data survival, update/rollback, source and prepared modes. V312 live IIS fixture previously failed HTTP 404; V313 result must be checked independently.
No production server, project data, or SQL instance touched. This is a staged candidate and NOT completion of the 13-point owner acceptance contract.

## V314 follow-up — owner requires direct Main development
Initial V314 Windows build and new generic source discovery tests passed. The older V300 source guard failed because it asserted the superseded source-scanning implementation. The guard now verifies the same archive exclusion, traversal and reparse-point requirements through GenericSourceDiscovery, not the old method calls. Runtime regression remains mandatory. Owner explicitly requested all further work directly on main, so the next commit includes V314 in main ancestry without force push. The dedicated deployment path remains a safety gate until generic deployment parity.

## V315 — single dependency policy and Neutral
- Source page owns the selected project dependency policy. Project Settings and the legacy specialized dialog only display it; the latter cannot alter it or request it again. Global per-build defaults remain independent.
- Neutral was not implemented by V313; define it as project/toolchain-owned dependency source/cache configuration, not as Offline Only or Hybrid. No GWD NuGet config or --packages injection for normal Neutral restore. Existing npm standard flags remain; no forced offline/prefer-offline/cache flag in Neutral. Explicit cache preparation is disabled in this mode.
- Preserve Offline Only, Hybrid, Online; do not change Fast artifact eligibility. Existing project policy is preserved on load; selecting a different build mode applies the configured default as before.
- Fix the synthetic WorkspaceSync fixture to provide its intended real net9.0 metadata and no unrelated Node frontend; do not bypass the pre-mutation source contract check. Previous Main CI build and source guard checks passed but this old fixture failed at the newly introduced gate (run 46883283751).
- Main development authorized; full generic IIS/provider lifecycle, elimination of the legacy application-specific window, and real deployment acceptance still open.