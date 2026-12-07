# V390 — generic one-time SQLite startup initialization

Baseline c51d785acb6aa11083cebcf4f7df3399b97709d7. This is an opt-in source implementation, not Windows acceptance.

A repository-root deployment.manifest.json (schemaVersion 1) and the identical published manifest can declare:
```json
{"database":{"provider":"SQLite","connectionStringName":"Sample","initialization":{"mode":"GwdStartupOnceV1","relativeFile":"database/Sample.db"}}}
```
The file must exactly match the declared child of Project Settings / Persistent data. Choose a new dedicated empty data root; create only the required parent directories. The existing named SQLite connection template is rewritten by the normal GWD writer. The operator must explicitly select Application initializes, and GWD must create and verify a new exclusive stopped IIS site and pool in this same attempt. Existing or retried targets cannot issue a new marker. After the ordinary scoped persistent-data ACL setup, GWD writes a new <database>.gwd-initialize containing GWD-SQLITE-INITIALIZE-V1 and a newline; it does not execute application code. The app must consume the marker without overwrite, initialize its own schema under its runtime identity, and retain durable evidence to prevent repeated initialization. Missing or partial databases require explicit application-owned recovery. HTTP and database verification are required after issuing authorization.

No application-specific names, default ports, authentication changes, SQL schema/grant changes, arbitrary commands, or changes to existing non-opted-in workflows. Existing data is not deleted. Generic SQLite database-only backup does not imply coordinated backup of external assets. Configure actual Windows access and health endpoint in the existing profile. Source fixtures cover authorization, stale marker, consent and nonempty storage; actual .NET build and Windows/IIS runtime acceptance NOT_RUN.
