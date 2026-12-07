# V387 — Existing Data Protection keyring ACL repair

Evidence: V386 screenshot, 2026-12-07, deployment elapsed 03:07; "Keyring has a broad public/group access rule; existing keys and ACL retained." The exact SID, directory contents and old ACL are not available. V386 only repaired an empty default ring.

V387 scopes repair to the selected local Full IIS Deploy dedicated application-named Security Windows default under CommonApplicationData, with identical resolved source/host/staging keyring path and exclusive application-pool identity. No custom/foreign keyring permissions are revoked. Inspect source/host ACLs before native Build/Publish, and exact staged config again before STOP. Report SID/mask/inheritance without logging key XML or credentials. Actual ACL writes require existing target mutation ownership and verified stopped pool.

Bounded flat standard key and revocation XML only; reject subdirectories, unexpected files, reparse points, hardlinks, unsupported/noncanonical/null ACLs, foreign pool entries and mixed deny/public grants. Read handles prevent concurrent ordinary key data writes/deletes. Plan all ACLs before writing; remove known broad allow ACEs, preserve other grants/owner, protect repaired DACLs from inheritance and grant the same pool Modify plus SYSTEM/Administrators management rights. Verify final ACLs and original bytes. Partial hardening never restores broad grants. External administrator races and DPAPI decryptability are not certified by ACL inspection. Existing nonstandard rings fail closed rather than automatically changing permissions.

V386 pending initial transfer retries retain the original owned initial journal and unique previously recorded site ID; exact current target verified stopped/autostart disabled; existing minimal transfer ownership checks retained. Complete autostart only after mandatory runtime/release verification.

Acceptance: Windows Release Build and FullRedeployRecoveryTests NOT_RUN. Verify on isolated target first, then retry with Backup/Keep Previous OFF. Do not delete the live keyring or database. No live operations performed by source agent.
