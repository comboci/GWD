# GWD-AUD-60R stage 3 — proven independent static file transfer

Source-only on main; baseline 4065f53c7f194114b054517547e7d1a66206e06d. BUILD_NOT_RUN / TEST_NOT_RUN. Extends stage 2.

## Explicit product contract (not a product edit)

Opt-in for a literal one-to-one startup-project Content item in a dedicated runtime-served folder outside wwwroot:

```xml
<ItemGroup>
  <Content Include="GwdIndependentStatic/banner.png" CopyToPublishDirectory="Always" GwdIndependentStatic="true" />
</ItemGroup>
```

The same relative path is expected in the native publish output and the IIS target. The application owner declares that the content is served directly from that physical folder at runtime, independent of compilation, embedded resources, generators, asset fingerprints, precompression and static-web-assets manifests. The item does not configure runtime serving or add a new route. This is a narrow opt-in convention, not permission to bypass arbitrary MSBuild Content items. GWD verifies the actual native Publish mapping and bytes before recording ownership. The closed literal SDK graph from stage 2 is still required: package-free, Node-free, no custom targets/imports or external source inputs, no nested/shared project directories. Resource-file (.resx) indirection is refused for this opt-in. The folder accepts explicit ordinary filenames and extensions only; no globs, Link/TargetPath, CopyToOutputDirectory, transformations, extra files, dotted/fingerprinted chunks or generated sidecars. SDK Static Web Assets metadata referencing this folder prevents the proof. Regular wwwroot, Vite/dist, generated manifests, application version and frontend changes are not inferred to be independent.

## Decision and metadata

The existing operation, checkout, target and volume leases span the shared GUI/CLI planner. The private single receipt is invalidated before mutation. Schema 1 remains compatible for projects without opt-in files. Schema 2 adds a hash of the compiler-effective scope excluding only the explicitly declared static file bytes, and at most 64 exact relative source/target paths with SHA-256 hashes. The declaration, all other source inputs, effective policy/options, SDK/config/environment and native cache still contribute to the proof. Receipt size is bounded to 64 KiB, mapped file bytes to 64 MiB each and 256 MiB total. No Publish payload, archive or mirror is retained.

A trusted cold/previously proven standard Publish and successful differential transfer must establish exact source/published/hosted mapping bytes. An unchanged warm run retains the stage-2 NO_CHANGES behavior. A static-only run requires equal nonstatic input and native cache hashes, exactly the same mapping set, a previous success receipt, all hosted bytes/markers matching the old receipt, and fresh read-only physical target identity. Each changed file is rechecked against its old hosted SHA-256 and protected-path policy, copied through a per-file temporary file verified against the new source SHA-256, then replaced. Nonstatic hosted bytes, current source/cache, mapped new bytes and target identity are revalidated before committing the new receipt after scratch cleanup. No extra files are created and no files are removed by this path. Build=0, Publish=0, npm=0, tsc=0, Vite=0; PublishStatus=NOT_RUN, TransferStatus=SUCCESS and copied count equals changed mapped file count. NO_CHANGES remains distinct.

Unknown/missing/changed mapping, source scope, cache, manifest, destination drift, protected paths or absent receipt do not authorize a static copy; ordinary native Publish + differential transfer is the fallback before mutation, except existing safety violations which block the operation. Once static transfer is selected, any failure/partial copy/cancellation is reported and no automatic Publish or new success receipt follows. Filesystem leases coordinate GWD operations; arbitrary external writers are not transactionally locked. A process crash can leave an interrupted per-file temp, which prevents a matching hosted proof; it is not a retained Publish payload. Unknown files are not silently deleted. General old-cache repair and managed file retirement are later work.

## Owner Windows acceptance plan (not executed)

1. Clean exported supported SDK fixture, explicit literal mapping and runtime serving, clean bin/obj, dedicated target: first Fast must invoke one normal Publish and prove mapping; unchanged Fast must return NO_CHANGES without Build/Publish/npm/copy. Change one mapped file (also test same-size and unchanged timestamp): STATIC_ONLY, Publish NOT_RUN, exactly one copied file; verify new content over HTTP and unchanged backend/manifest/native cache bytes. Repeat unchanged; NO_CHANGES.
2. Change two mapped files; only those two copy. Change a C# source, project/version metadata, toolchain, config or ordinary wwwroot asset at the same time: no STATIC_ONLY. Vite/fingerprinted asset, manifest references, resource indirection, malformed declarations, globs, linked files, path escape, duplicate mappings and unmapped files never authorize copy-only. Add/remove/rename mapping: normal Publish, no unproved retirement.
3. Modify/delete mapped target, modify nonstatic target or known recovery marker, change target identity, change preservation settings, remove cache, invalidate/corrupt receipt: no static overwrite based on unproven ownership. Preserve user data, DB, keyring and protected files. Test schema-1 no-op with no static declarations.
4. Cancel before/during copy, lock source/destination/temp, interrupt after first of two copies, mutate source during copy or other hosted bytes before final recheck: FAILED/CANCELLED/PARTIAL as appropriate, no new receipt or automatic Publish. Next operation uses conservative fallback. Verify no retained Publish payload, no SQL/IIS mutation, no forced restart, no automatic fallback to Full.
5. Match GUI/CLI effective dependency policy and result, record actual compiler/child process counts and copied files independently. Benchmark source/SDK/host evidence I/O against ordinary Publish. No performance or runtime acceptance claim until measured.

NSPOffice is not modified and its project-owned frontend targets remain outside this restricted proof. NSP-BUILD-01 and subsequent GWD backend/frontend stages are open.
