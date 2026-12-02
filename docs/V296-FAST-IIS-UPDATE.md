# V296 — first guarded Fast IIS Update trial

Base: V295 main. No ZIP workflow or new deployment mode. Incoming Git checkout remains the source; source/workspace SHA256 verification precedes build selection. Workspace inventory is reused for the initial fingerprint instead of scanning both trees again.

## First-run and retry behavior

Use local Single Folder IIS, Offline Only, Node frontend with package-lock.json, Create Backup Before Deployment and Keep Previous Deployment for Rollback. A successful full build with valid source version and UI version contract establishes an isolated pre-activation artifact in DeploymentRoot/Staging. Its receipt is committed under AppData/FastBuildBaselines only after the IIS attempt resolves and success markers are cleared. It is not created by Fast Local Test. The cache may contain the same configuration/credentials already present in staging: keep the staging root access restricted. Prior candidates are retained for explicit reviewed cleanup in this initial trial; account for disk usage.

On a subsequent Fast IIS Update:
- Exact verified inputs, dependency mode, configuration, toolchain/environment and version: copy and verify the prior staged artifact (never copy the live IIS tree), issue a fresh release marker, retain normal activation/rollback/health/identity checks; no frontend or backend compiler.
- If an application's maintainers have explicitly established frontend independence from backend compilation, static-web-assets metadata and other code-generation steps, they may supply a source-root gwd-fast-update.json with schemaVersion: 1, backendIndependentOfFrontend: true, frontendPath matching the actual API ClientApp path and outputDirectory: "dist" or "out". Only unchanged backend inputs, unchanged frontend package manifests, unchanged version, configuration and toolchain permit frontend-only build. npm ci is offline; the exact declared generated output is rebuilt. This is not a default assumption about arbitrary projects.
- Changed backend, dependency manifests, version, toolchain or configuration; missing/invalid receipt; changed artifact; missing strict live release evidence: automatic full dependency/build/publish pipeline in the workspace clone. The requested UI mode remains Fast IIS Update. Incomplete prior deployments still use V293 recovery. Full fallback and artifact reuse retain the prior payload.
- Backend-only frontend reuse and generalized per-project compilation shortcuts are deliberately not enabled in this first trial. Build results are not inferred from Git commit names or source version alone.

Log markers: [FAST][PLAN] VERIFIED_ARTIFACT_REUSE, FRONTEND_ONLY, [FAST][FALLBACK], [FAST][CACHE]. Compare two consecutive deployments of the same checkout and a new source version. Capture Build Performance and actual elapsed time. A first successful deployment may take the normal full-publish time.

Source guards: node tests/verify-v296-fast-artifact.cjs. Isolated plan smoke: dotnet run --project src/DeploymentManager.SmokeTests -c Release -- --fast-artifact-plan. Windows build, IIS, SQL/data/rollback acceptance and performance benchmarks are NOT_RUN in this editing session; test with an isolated target before production use.
