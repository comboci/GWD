# V341 — SQLite database-only online backup

Standard local IIS projects with an explicitly selected SQLite database have two independent operations on Review and deploy: Create recovery point now (existing coordinated application/database backup with controlled IIS outage), and SQLite online backup (DB only). The new action uses the same native SQLite Online Backup API as the Portfolio adapter and never stops or starts IIS. Its source is the database file explicitly selected in the project profile, not a discovery of every effective application connection. Use a private, external backup root.

Database-only snapshots are under GWD-SQLiteOnlineBackups; isolated drills are under GWD-SQLiteOnlineDrills. The snapshot and sqlite-online-backup.json are a distinct receipt type, not a deployment recovery point. Only completed and verified payloads can be restored to a new directory. No production data overwrite or IIS cutover is performed. Keep external attachments and other databases in a coordinated recovery plan.

Windows acceptance still required. Native Linux test_v339_sqlite_backup.py and test_v340_generic_sqlite.py cover SQLite invariants; test_v341_online_lifecycle.py is a portable lifecycle oracle rather than execution of the Windows GWD GUI/service. The existing Windows synthetic recovery and WAL fixtures have additional cases.
