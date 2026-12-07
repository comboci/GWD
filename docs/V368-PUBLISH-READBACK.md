# V368 — GWD-A05 remove one prior-output hash pass

On fixed-folder republish, the first check validates the ownership receipt
and ordered complete file/directory layout without reading file contents.
A full digest comparison is still mandatory immediately before moving the
old generation, then again before cleanup, with per-file pre-delete hashes.
No ownership checks are removed at the mutation boundary. This reduces the
successful repeat from four full prior-payload byte passes to three, based
on source only. Bytes changed without a layout change may now be rejected
after staging rather than before the compiler, with the original intact.

Windows acceptance NOT_RUN: compare unchanged republish; added/removed file
and directory; changed bytes at identical path/timestamp; replacement marker
failure; prior-file write during finalization; current output untouched when
ownership cannot be established. Record elapsed preflight, commit, cleanup
and actual bytes. Do not compare estimated times or weaken content proofs.
