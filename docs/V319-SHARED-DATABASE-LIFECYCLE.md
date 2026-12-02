# V319 — shared database lifecycle checkpoint
Baseline 8120b64e291f1cb3ed17f6cac6e5b4764cbb2bf5. This is a staged migration, not final generic deployment acceptance.

- The GUI and CLI call the same placement, provider preparation and post-start verification path. No database or host changes during implementation.
- SQLite startup-owned first initialization is permitted only with existing explicit profile consent and a valid external path. No empty database is fabricated. Orphan sidecars block initialization. After startup, file existence and the SQLite format header are mandatory. Header checks cannot prove schema, integrity or that the app uses the file.
- SQL Server retains the existing preparation service and scoped placement requirement. Administrative connectivity and catalog existence are not application login verification.
- Removed the unconditional Portfolio menu. The recognized legacy contract still uses the dedicated source route; its safeguards remain until generic parity. Do not remove its safety gate merely to enable Next.
- Next migration gates: declared application-owned initialization with explicit command/identity controls, runtime configuration binding for data roots and provider selection, generalized IIS Windows authentication and access policy, consistent physical backup/restore, and equivalent live IIS regression. Current generic named-connection writer and existing SQL grants remain legacy-compatible.
- GitHub Actions remains manual only. No Build, Runtime or IIS execution authorized through Actions. Local C# and Windows tests not run in this environment.
