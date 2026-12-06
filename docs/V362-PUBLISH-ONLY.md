# GWD V362 Publish Only

Publish Only opens from the Build Mode selector. It does not change the stored
deployment mode. The same operation is available as `publish-only` in the CLI.
It uses one SDK publish in the selected original checkout and does not
independently build, restore, run npm, copy the source, make an archive, pull,
clone, inspect IIS or connect to SQL. SDK/Node/npm version probes are read-only.

The working project keeps its native bin, obj and dependency caches. Use an
owned, previously unmodified destination for repeat runs. GWD stages a fresh
payload, verifies it, then replaces the owned folder instead of overlaying it.
Deleted/renamed output paths cannot survive solely because the destination
used to contain them. This is not a promise that a custom project's native
Publish target correctly tracks its own generated assets. Published single-file
and AOT layouts are not qualified by this V362 verification profile.

The application never returns NO_CHANGES based on a GWD cache. MSBuild owns
the backend graph. The selected project owns its frontend and any stronger
incremental contract. The NSB Office source at `0f93d2d` already chooses its
incremental frontend by default outside CI and calls its own verifier; no
Office implementation or version is copied into GWD. Other projects retain
ordinary SDK behavior. Project configuration and trusted MSBuild/package
scripts still determine what the SDK does. GWD does not sandbox such scripts.

Use trusted source and a private staging/output parent. The receipt is local
ownership/snapshot evidence, not a cryptographic signature against a user who
can rewrite both the payload and receipt. Do not edit outputs or recovery
directories during publication.

## Interrupted publication

Cancel/Esc and CLI Ctrl+C request cancellation. The SDK invocation has a
30-minute bound. Process-tree termination is best-effort. If completion cannot
be established, GWD returns RECOVERY_REQUIRED and leaves the checkout marker,
staging and last good output intact. Do not retry on that checkout until a
qualified operator confirms all children exited and inspects the paths listed
in the result. If the final path is missing and a previous folder remains,
inspect its ownership receipt and restore it before discarding staging.
No automated restart or recovery deletes a folder from an earlier process.

## Timing evidence

The GWD log records measured preflight, prior-output verification, SDK publish,
output verification, finalization and cleanup, plus total wall time. The CLI
JSON carries these stage records, direct commands (including version probes)
and the captured SDK target/task timing summary. Under MSBuild, NuGet Restore,
backend compile and frontend Exec can overlap other target timings. Their
reported totals are diagnostic, not components to add to GWD wall time.
Fingerprint, npm ci, TypeScript and Vite times are not guessed when the project
does not report independently attributable durations. Use project-provided
timing or isolated process observation for those columns in acceptance.
