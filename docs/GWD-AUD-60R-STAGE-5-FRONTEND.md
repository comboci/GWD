# GWD-AUD-60R stage 5 — locked independent frontend

Source-only on main; baseline 884ff8819390e20bf9ba10b2dcc88104b34798e0. BUILD_NOT_RUN / TEST_NOT_RUN. This extends stage 2–4. No NSPOffice changes.

## Explicit product-owned opt-in, not a generic skip flag

The Fast adapter supports the same closed literal SDK Web/library graph, now with one narrowly defined two-way independent Vite frontend. No implicit skip of npm targets is authorized. The product owner must declare the actual input/output boundaries, runtime serving and obsolete-file retirement permission. GWD verifies exact project XML, not merely a target name or a guessed SkipClientBuild flag. The following is the supported contract for a fixture/product choosing to adopt it; this commit does not change any product.

Root gwd-fast-update.json (adjust frontendPath to the literal startup project location):

```json
{
  "schemaVersion": 1,
  "standardFastFrontend": "gwd-independent-v1",
  "frontendPath": "src/Api/ClientApp",
  "outputDirectory": "dist",
  "publishDirectory": "GwdFrontend",
  "backendIndependentOfFrontend": true,
  "frontendIndependentOfBackend": true,
  "retireOwnedFrontendFiles": true
}
```

Startup csproj must contain the following literal exclusion and both exact targets (the other properties and references still obey the existing supported SDK graph):

```xml
<PropertyGroup>
  <DefaultItemExcludes>$(DefaultItemExcludes);ClientApp/**</DefaultItemExcludes>
</PropertyGroup>
<Target Name="GwdBuildFrontend" BeforeTargets="PrepareForBuild" Condition="'$(DesignTimeBuild)' != 'true' And '$(GwdFrontendPrepared)' != 'true'">
  <Exec WorkingDirectory="$(MSBuildProjectDirectory)/ClientApp" Command="npm ci --include=dev --include=optional --include=peer --no-audit --no-fund" />
  <Exec WorkingDirectory="$(MSBuildProjectDirectory)/ClientApp" Command="npm run build" />
</Target>
<Target Name="GwdPublishFrontend" AfterTargets="ComputeFilesToPublish">
  <ItemGroup>
    <ResolvedFileToPublish Include="$(MSBuildProjectDirectory)/ClientApp/dist/**/*">
      <RelativePath>GwdFrontend/%(RecursiveDir)%(Filename)%(Extension)</RelativePath>
      <CopyToPublishDirectory>Always</CopyToPublishDirectory>
    </ResolvedFileToPublish>
  </ItemGroup>
</Target>
```

ClientApp/package.json build script must be one of the supported literal commands: vite build --outDir dist --emptyOutDir; tsc --noEmit --incremental false && vite build --outDir dist --emptyOutDir; or tsc -b --force && vite build --outDir dist --emptyOutDir. The compiler runs only when a frontend rebuild is required; the last form forces a TypeScript check on actual changed inputs rather than on every Publish. Generated TS caches must stay under the declared generated folders (for example node_modules/.tmp). No root install/build lifecycle hooks, linked/workspace/local packages, external npm configuration or custom SDK import/target. Lockfile v3 with HTTPS/integrity-qualified packages and actual matching installed lock, local Vite/tsc tools and installed-tree bytes is required. Fixed co-installed Node/npm CLI is fingerprinted without version processes. The product must serve GwdFrontend directly from the physical published directory; the targets do not configure serving. ClientApp and GwdFrontend must remain outside SDK Static Web Assets dependency/manifest registration. Vite manifests inside dist are ordinary frontend assets, not SDK manifests. Ordinary non-opt-in wwwroot/Vite integration remains owned by the native Publish path; no claim that its npm/tsc/Vite processes are skipped.

## Decision and evidence

Separate npm dependency key, complete installed node_modules digest, frontend build input key, generated dist digest and dedicated host mapping. Inputs include package.json/lock, frontend sources, version/global non-C# metadata, toolchains, effective dependency policy and environment. The explicit two-way independence excludes only covered backend C# and separately proven independent static bytes from UI build inputs. If the prior successful install proof matches actual installed-tree bytes, skip npm ci. If frontend inputs, locked tree and output bytes match, skip npm run build (therefore no product-owned tsc/Vite invocation on this verified path). Otherwise run at most one npm ci if needed and one build if needed; verify actual locked installation and fresh dist/index.html, unchanged authored/native cache evidence. No automatic retry. Node_modules and dist are reserved product-owned generated directories; do not use them to store user data. Offline Only uses existing offline runner scope and --offline; Hybrid uses existing prefer-offline/shared cache policy. Proof is conservative and bounded; repeated full-byte scans require performance validation.

The existing single bounded metadata receipt gains optional frontend proof, bound to its successful input/cache/host digests. It is invalidated before mutation and written only after successful transfer and scratch cleanup. Native-unproved successful publication may establish a frontend-only receipt which permits npm reuse and exact old frontend ownership, but cannot authorize NO_CHANGES, STATIC_ONLY, FRONTEND_ONLY, or native incremental cache repair. No second persistent payload/cache mirror. Existing native node_modules, generated dist, bin/obj and NuGet caches remain native project/toolchain state. No retained Publish output.

## Transfer and failure semantics

When full prior native/host evidence matches and only frontend authored/dependency/output state changes, FRONTEND_ONLY prepares UI and transfers its exact generated inventory, without dotnet Build or Publish. New/changed chunks and manifests precede HTML/index. The previous whole hosted receipt establishes old directory ownership; obsolete files are deleted only after actual hosted directory equals new inventory plus exactly prior-owned obsolete files, and each old byte hash and protection/path policy is rechecked. Never delete unknown files or directories; reject case-only/file-directory conflicts. Mixed or backend changes use one SDK Publish with the prepared flag only after revalidating the exact contract immediately before the invocation; registration target remains active and actual published UI bytes must match dist. For mixed Publish, old obsolete retirement is permitted only with freshly reconfirmed old host ownership and same exact union validation. Without proof, unknown extra files stay and can prevent a new full matching receipt. Any selected direct failure/partial/cancellation is terminal with no automatic Publish, rollback or success receipt. Runtime serving is NOT_VERIFIED.

## Expected behavior in the supported contract (not measured)

| Case | npm ci | npm run build | dotnet publish | transfer |
| --- | ---: | ---: | ---: | --- |
| Full proven unchanged | 0 | 0 | 0 | NO_CHANGES, zero files |
| C# only, trusted native graph and UI proof | 0 | 0 | 1 | BACKEND_INCREMENTAL/differential |
| UI source only, valid lock/tree, full native/host proof | 0 | 1 | 0 | FRONTEND_ONLY, changed/new/owned obsolete |
| UI lock change with full native/host proof | 1 | 1 | 0 | FRONTEND_ONLY |
| Missing/modified locked tree | 1 | 1 | 0 or 1 | depends on native/host proof |
| Missing/dist drift, valid installed tree | 0 | 1 | 0 or 1 | depends on native/host proof |
| Unproved ordinary native cache but verified UI proof | 0 | 0 | 1 | conservative clean native or standard Publish |
| Unsupported project/target/manifest graph | project-owned | project-owned | 1 | ordinary SDK publication |

Counts are expected top-level commands, not observed process/child counts. Actual TypeScript/Vite/CoreCompile invocations are not inferred from npm or dotnet counts.

## Windows acceptance plan — NOT_RUN

1. Construct the exact SDK fixture and validate normal Direct/Compile/Full target behavior as well as Fast cold output and runtime GwdFrontend serving. Check actual SDK target order, exclusions, published output inventory, native/hosted assembly equality, and no Static Web Assets manifest dependency. Verify exact contract admission; absent/altered target, custom props/imports/packages, ordinary wwwroot/Vite or external npm config must not receive the prepared flag.
2. Warm identical full proof: no dotnet/npm/tsc/Vite and no file writes. Modify C# API and Library; verify frontend npm ci, tsc, Vite all zero when their proof is valid, one native Publish and correct MSBuild project/ref behavior. Test stage-3 independent static and no-op regression.
3. Modify UI TS/CSS/assets with same-size/same-time ZIP edits, rename/add/remove Vite chunks, lock/package and version metadata; verify actual child-process counts and old/new asset correctness. A valid lock/tree skips install even when a UI build is needed; lock/tree/toolchain drift requires locked install. Missing/changed dist alone triggers build, not install. Version/non-C# global inputs conservatively affect UI and native scope. Test unknown/protected output, stale obsolete files, case and path collisions, missing tools and invalid install lock. Test exact same bytes regenerated.
4. Test isolated native fallback, frontend-only receipt reuse without native skip, interrupted/cancelled npm, changed input during preparation/Publish/copy, locked files, target drift and partial obsolete retirement. Verify no false success receipt and no automatic extra Build/Publish or IIS/SQL mutation. Verify temporary output cleanup.
5. Compare GUI/CLI policy and outcomes; record actual top-level npm ci/npm run build/dotnet build/publish, actual child tsc/Vite/CoreCompile, transferred and retired files separately. Benchmark evidence hashing I/O independently. No performance/runtime acceptance until measured.

NSPOffice remains outside this specific contract; its own BuildClientApp/npm ci/tsc/Vite targets require separate NSP-BUILD-01 product authorization and work. No Build, Test, Restore, Publish, IIS, SQL, Actions or runtime validation was performed.
