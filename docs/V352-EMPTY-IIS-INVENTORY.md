# V352 — Empty IIS inventory after Clean IIS

Owner reproduction (Windows, GWD V351): unfiltered appcmd list site /xml returned a complete empty appcmd XML envelope with native exit code 1; an independent Get-Website query returned 0. V351 rejected the inventory during port preflight and site selection.

V352 normalizes only exit 1 on an exact unfiltered inventory with clean stderr and a complete empty XML envelope, independently confirmed by read-only Microsoft.Web.Administration.ServerManager collection count. Name-only empty responses require the same XML and count evidence. Unknown, malformed, truncated, denied and nonempty contradictory results remain blocked. Filtered lookups and mutating commands cannot use this exception. Background counts no longer silently turn command failure into zero.

Port checks, UI bulk and legacy inventory, initial deployment and physical-path lookup share the reader. No site, pool, folder, recovery marker or database is created or changed by the reader. Existing safety, confirmation, port conflict and recovery checks remain in force.

## Acceptance pending
- Build V352 and run tests/IisSafety.Tests (fake runner; no IIS changes).
- On the already clean Windows test host, open Full IIS Deploy, refresh IIS and verify zero sites are represented as a valid inventory. Confirm port 8080 is free.
- Select create-if-missing, verify explicit first-install plan, then deploy after successful staging. Verify created site/pool, HTTP health and expected source version.
- Verify existing sites and conflicting port scenarios still block appropriately; verify Fast IIS Update still requires an existing baseline. Do not clear unresolved recovery evidence without review.
- Windows build and real IIS deployment are NOT RUN at commit time.
