# GWD-FULL-REDEPLOY-RECOVERY-01 — V293

Base: main 2ab5b407cf0f277672f324a488c92445d5a7860b (V292).

Root cause: both .deployment-incomplete and the independent IIS write-ahead .unresolved markers blocked subsequent deployment. Merely deleting them would defeat the exclusive-site/pool/path/volume recovery contract.

## Recovery
A real local deployment can adopt a matching prior attempt under all exclusive leases. New journals persist exact hashed target keys and physical root; older journals require the complete matching legacy site/pool/path and physical sibling markers. Unknown, foreign, unsafe or missing evidence stays blocked. Existing Single Folder targets with a valid GWD incomplete marker or matching prior journal force Full IIS Deploy and verified backup/retention. Prepared publish retains complete replacement semantics and requires a valid manifest and both payload hashes; Fast Local Test remains compile-only. The previous markers are not rewritten during build or failed retry. Only successful health plus API/frontend release checks and commit evidence permit resolution. Failed swaps and rollback retain displaced payloads. Missing/ambiguous physical targets and versioned/remote recovery are not automatically adopted.

## HTTP
The existing site's selected HTTP host/port binding is verified. No HTTPS binding/certificate is created, no other site binding is changed, and no redirect is followed by local health or release probes. HTTPS_REQUIRED, HTTPS redirects and IIS SSL-required responses are classified. Missing/conflicting HTTP bindings are reported rather than silently taken over. Recovery requires the configured health endpoint, not a 404/root fallback. Existing application-level HTTP policy and Production environment are not rewritten.

## Persistent data
Full deployments retain previous payloads and backups rather than garbage-collecting unclassified app data. Conventional top-level persistent folders and explicitly declared literal relative PreserveProductionDirectories are copied and SHA-256 verified before activation; rollback carries recognized current data forward and retains displaced copies. Mutable paths inside hashed wwwroot and executable collisions are blocked rather than weakening integrity. Application-configured external data paths remain the recommended contract. SQL preparation remains create-if-absent; no database reset/drop is introduced. Existing appsettings preservation remains; IIS pool identity is unchanged.

## Keyring contract
Use DataProtectionKeyRingPath (absolute external directory) and optional DataProtectionRequiresUserProfile in the profile, or existing DataProtection JSON path keys (KeyRingPath, KeysPath, KeyPath, KeyDirectory, KeyRingDirectory) and supported web.config environment-variable forms. Existing paths must agree; GWD will not silently migrate an existing keyring or switch pool identity. New directory ACL is private (SYSTEM, administrators, selected virtual AppPool); existing files are not rewritten, broad/foreign-pool ACLs fail closed, and intended Modify access is verified. DPAPI-related Load User Profile is enabled only when configured. An explicit profile path can populate DataProtection:KeyRingPath in staged Production settings, but the application must consume that setting. Custom service identities and application-specific storage conventions require an explicit verified contract.

## Verification
Source-only checks: node tests/verify-v293-recovery.cjs. Isolated Windows synthetic suite: dotnet run --project src/DeploymentManager.SmokeTests -c Release -- --full-redeploy-recovery. Build: dotnet build DeploymentManager.sln -c Release. Live IIS/SQL, startup and health failure/retry, actual attachment and keyring access, rollback, and repeat deployment must be exercised on a disposable Windows host with test DB and test data; never run destructive acceptance against production. The editing session has no Windows/IIS or dotnet SDK. No live data or server was modified.

The historical V290 exact-lineage review remains tied to its historical commit. No new branch or production deployment is part of this source change.
