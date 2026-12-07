# V373 — protect mutable files in both release rollback paths

Prior behavior: manual preparation enumerated persistent files, but automatic
directory rollback only received configured preserved files/directories. A
non-listed local database, SQLite sidecar or protected key at the top level
could therefore be replaced by a historical copy when the previous release
was activated. This is a source finding, not an observed production incident.

The shared preparation now inventories both the live and prepared tree before
copying anything. Conventional mutable files and the configured local database
path receive the same live-byte and no-resurrection checks as explicit profile
files. Immutable release contracts and files in the integrity-bound frontend
are rejected rather than silently overlaid. This is a release rollback, not a
database restore, and does not add SQL Server mutation or modify backup media.

Windows/IIS and synthetic fixture execution: NOT_RUN. In the operator's
disposable fixture, check current root database and sidecars, an explicitly
configured database with a different extension, previously deleted data,
a conflicting web-root file and a mid-preflight rejection. For a live SQLite
deployment also verify that no independent writer remains; file copies alone
are not proof of SQLite online-backup consistency.
