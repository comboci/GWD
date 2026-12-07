# V369 — GWD-A06 release packaging source identity

`publish-latest.ps1` resolves a Git commit before packaging and publishes
its archived tracked tree from an isolated local directory. It does not
publish dirty worktree content under that SHA; the recorded version and
copied documentation come from the same exported tree. Metadata records
the built EXE SHA-256, source commit, provenance and configuration. It does
not claim deterministic SDK/dependency resolution or binary signing.

For development or an unpacked source ZIP, `-LocalUnverified` explicitly
builds the provided files and writes a uniquely named local-preview output,
never the official latest/version folder. It intentionally records no
commit identity. The legacy build-release.cmd remains a development build
script, not proof of an official release source.

Operator acceptance NOT_RUN: Pin known committed bytes while leaving a
different local edit, verify the version and released EXE identity, repeat
in a source-only ZIP with the preview option, verify no official outputs
change during preview or failed build, inspect cleanup and rollback.
