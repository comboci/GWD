# GWD V384 — verified empty initial IIS retry

The V382 deployment log records a successful initial IIS creation with stopped site/pool, then a false PowerShell progress failure before FILE_DEPLOY. V383's generic recovery gate required Backup Previous Build and Keep Previous Deployment even for this case.

V384 permits only a matching, complete inherited initial-attempt journal with no file mutation and no activation stages, an existing strictly empty dedicated target, and a fresh stopped IIS identity proof for source-based modern .NET Full IIS Deploy (wildcard binding). Unknown/nonempty paths, changed or missing site identities, unsafe markers, prior file transfer, and other recovery scenarios do not bypass protection. The first-install staging and activation contract is reused; the previous history and markers remain until the normal verified recovery completion. Backup/Keep Previous preferences are not changed.

The startup window and main form both use the assembly-derived ProductInfo.DisplayVersion.

## Acceptance (not run here)
- Build Release and run FullRedeployRecoveryTests on Windows.
- On an isolated replica of the V382 failed first install, retry using Full IIS Deploy with Backup Previous Build and Keep Previous Deployment OFF. Verify the current marker owner, empty target, stopped exclusive site/pool, staged payload, deployment, startup, health, commit, marker resolution and historical journal retention.
- Repeat with an unexpected hosted file, foreign marker, mismatched binding, started pool, interrupted file transfer, and changed site ID. The empty-target exception must not allow unverified replacement.
- Verify both window titles display V384 from ProductInfo. No changes to database or IIS were made by source agent.
