# V360 — Clean IIS and dedicated new-site physical root

Baseline: V359, 1c72596b8bd70017378dd578a23efdc0161f6771. Owner reports residual physical IIS directories/content and a deployment aimed at the shared wwwroot.

## Confirmed source findings

1. Legacy default-site settings in the wizard constructor and location validation forced the shared wwwroot. New-site selection cleared only the default flag and inherited the old physical path.
2. Successful Clean IIS invalidated environment evidence but retained the deleted site's selection and hosting path; a saved Existing target could therefore be reused or hide setup stages.
3. V353 physical cleanup already included all eligible inetpub files and non-standard folders, but one deletion inventory could miss files created during the pass; transient disappearance during live inspection could abort preflight. Existing logs did not identify remaining content by IIS area. The actual residual paths on the owner's machine are not available, so the precise Windows failure cause is not established.
4. Initial provisioning already passed the approved root into Microsoft.Web.Administration and verified the root virtual directory, site ID, pool and binding. Retain that contract; strengthen the shared-root guard at UI, preflight, lease and actual creation boundaries.

## V360 changes

- Standard new-site suggestion is the actual Windows volume's inetpub/wwwroot/ApplicationName. A dedicated explicitly chosen alternative remains supported. Full IIS Deploy refuses shared wwwroot, inetpub, and IIS infrastructure subtrees. Existing targets are never silently re-bound.
- Successful/verified-empty Clean resets only the current unsaved selection to New and invalidates target evidence. Partial cleanup does not authorize creation or alter the saved project. Normal build and explicit first-install confirmation remain required.
- Clean performs up to three bounded sweeps with WAS/W3SVC stopped, prioritizes wwwroot, checks protected files/reparse points/paths before deletion, reports per-area counts and residual paths, verifies zero remaining eligible content before and after restoring original service states. Standard directory shells/ACLs stay intact. Possible database files/backups and unresolved recovery evidence block rather than being erased. External paths and the separate IIS configuration backup are outside physical deletion scope. New service-generated logs/history after verification are possible.
- The initial site is created using the approved dedicated path and HTTP binding, then verified against the actual site/pool/root/binding before activation. No IIS or SQL change was performed by this source patch.

## Acceptance

Source candidate, not runtime accepted. On an isolated Windows test host: populate a disposable IIS site and files in each inetpub area; run Clean twice and verify zero sites/pools/eligible content at completion and retained standard shells. Verify a locked/protected file, reparse point or partial cleanup cannot report success. Verify New after Clean chooses a named folder, no shared root is accepted, default-root legacy profiles require explicit correction, and custom existing sites are not rebound. Full deploy once, verify actual IIS website root, selected HTTP binding/pool, application payload location and health. Verify repeat Clean/Full and a second independent site. Build and live IIS/SQL acceptance not run by the development agent.
