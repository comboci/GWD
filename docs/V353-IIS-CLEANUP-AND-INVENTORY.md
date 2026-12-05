# V353 — Verified Clean IIS and empty inventory

Windows owner reproduction on V352: configuration removal was verified, but deletion stopped at a locked file under inetpub/temp/appPools; wwwroot retained published files. Separately the empty-list independent PowerShell proof timed out during port preflight (15 s) and site-list refresh (30 s).

- Clean IIS retains the two confirmations, verified configuration backup, path/DB/recovery safeguards and operation leases. Only WAS/W3SVC are stopped, in dependency order without forced dependent-service stops. Original running/stopped states are restored even after failure. Final inventory and physical counts must be zero after restoration.
- Physical deletion checks service state and paths, retries sharing/lock violations only, continues unrelated eligible deletions on ordinary IO/access failures, and reports residual counts and errors. Standard directory shells/ACLs are preserved. No file attribute changes or recursive deletion bypass.
- For an exact unfiltered AppCmd empty XML response with exit 1 and clean stderr, independently corroborate emptiness using bounded read-only local applicationHost.config and redirection.config snapshots. No additional PowerShell process. Shared/external, nonempty, changing or unsupported configuration fails closed. Successful live/nonempty AppCmd and filtered/mutating commands remain unchanged.
- Page-local read requests are linked to a lifetime cancelled before cleanup/exit; background inventory failures are logged and surfaced inline, not as modal exit errors.
- Existing databases, certificates, external site paths and unresolved recovery evidence remain outside the change. Configuration backups do not restore physical files.

## Candidate status
Windows build and IIS acceptance NOT RUN here; local environment lacks .NET SDK and IIS. Added pure configuration proof cases to existing IisSafety.Tests; run these on a supported SDK. Verify Clean IIS twice on the isolated local test host; verify zero sites, bindings, pools, eligible files and folders, initial service states restored, no residual modal after exit, and Full IIS Deploy first-install on empty IIS. Verify conflict/access-denied/shared-config and locked-file failures remain blocked. Do not clear unresolved recovery evidence without review.
