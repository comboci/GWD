# GWD V310 — candidate, NOT ACCEPTED

Parent V309: 4f8a707a529d6cfb0500e0e802a18a5818fa075a.
V309 Windows CI run 46867726006 failed compilation in the new SQL/IIS acceptance fixture, with two CS4007 errors. Await both inventories into arrays before Enumerable.SequenceEqual.

- Start window, recent profile inventory from Profiles and Projects, separate last-use sidecar, validated load and save/discard/cancel on switch. New starts blank with Auto Deploy OFF; loaded profile ON only enables explicit command.
- Project settings and shared global settings entry point; dependency center status/sync/test only. Existing saved profile paths not overwritten by editing global defaults.
- Application pool independent from site. No database name invented from application identity. Database modes SQL Server, Local Database, No Database, Unknown. Inspect versioned deployment manifest, selected project dependencies and named connection settings; unknown must be resolved. Legacy SQL profiles retain existing behavior.
- First SQL creation: read-only actual SQL inventory, show existing MDF/LDF without relocating; explicit default or custom existing dedicated directory for missing database, stored and scoped to selected instance/name. SQL service ACL remains prerequisite; no arbitrary permission grants, attachment or overwrite. Portfolio SQL plan now checks actual SQL. SQL Server paths are metadata, not necessarily in a connection string.
- SQLite/MDB/ACCDB: store selected file path, provider, connection key and creation policy in profile. Rewrite only named connection settings (existing legacy SQL aliases unchanged). No SQL provisioning for no-db/local-db. Missing SQLite requires explicit app-owned schema initialization; MDB/ACCDB requires existing valid file/template and compatible provider. Missing intended MDB path can be saved but deploy blocked. No fabricated schema or passwords in profile. External local database ACL, actual provider/schema, backup/restore and migration acceptance pending.
- Mandatory profile save before generic deployment; separately save recognized Portfolio form settings before Apply. No deployment triggered by saving or loading.
- IIS strict inventory before path lookup; valid missing site returns no previous deployment; invalid/denied inventory remains failure. Port binding/TCP/URL reservation check and warning, repeat at preflight. Existing IIS safety/recovery unchanged; generic fresh provisioning remains blocked until safe separately authorized provision/recovery tested. Clean IIS Websites read-only inventory only, destructive Apply intentionally disabled until complete recoverable backups, ownership and recovery validated.
- Preserve V305–V309 build optimization and dedicated HTTP/5088/Schema 3 target. No owner IIS, SQL, database, port 80, Portfolio or NSPOffice source modifications.

See TEST-REPORT-V310.md and the CI run for actual acceptance. No candidate benchmark or production approval claimed.
