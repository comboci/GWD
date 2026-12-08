using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class FullRedeployRecoveryTests
{
    internal static void Run(string root)
    {
        int count = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine("PASS: " + name); count++;
        }
        void Refuses(Action action, string name)
        {
            try { action(); }
            catch (IOException) { Check(true, name); return; }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException)
            { Check(true, name); return; }
            throw new InvalidOperationException("Expected refusal: " + name);
        }
        var sandbox = Path.Combine(root, "full-redeploy-fixture");
        Directory.CreateDirectory(sandbox);
        var locks = Path.Combine(sandbox, "locks");
        var journals = Path.Combine(sandbox, "journals");
        string[] targets = ["site:fixture", "pool:fixture", "path:fixture"];
        using (var prior = new IisDeploymentAttempt(locks, journals, targets, "prior", _ => { }))
        {
            prior.BeginMutation();
            prior.FilesChanged = true;
            prior.Stage("HEALTH", "FAILED");
        }
        var markers = Directory.GetFiles(locks, "*.unresolved");
        Check(markers.Length == 3 && markers.All(x => File.ReadAllText(x) == "prior"), "failed prior attempt retains all markers");
        Refuses(() => { using var other = new IisDeploymentAttempt(locks, journals,
            ["site:other", "pool:fixture", "path:other"], "foreign", _ => { }, allowFullRedeployRecovery: true); },
            "foreign target cannot adopt shared recovery owner");
        using (var retry = new IisDeploymentAttempt(locks, journals, targets, "retry", _ => { }, allowFullRedeployRecovery: true))
        {
            Check(retry.RequiresFullRedeploy, "same target automatically requires full redeploy");
            Check(markers.All(x => File.ReadAllText(x) == "prior"), "prior ownership preserved during build");
            retry.BeginMutation();
            Refuses(retry.Resolve, "unverified recovery cannot clear old markers");
            retry.Stage("HEALTH", "FAILED");
        }
        Check(markers.All(x => File.Exists(x) && File.ReadAllText(x) == "prior"), "failed retry retains prior evidence");
        var initialJournalPolicy = typeof(IisDeploymentAttempt).GetMethod("IsPreTransferInitialJournal", BindingFlags.Static | BindingFlags.NonPublic)!;
        const string initialIntent = "INITIAL_TARGET_CREATE_INTENT site=fixture; pool=fixture; root=fixture; binding=*:8080:; CLR=";
        bool QualifiesInitialJournal(bool changed, bool resolved, string fileStage, string startStage, string intent)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new {
                MutationStarted = true, FilesChanged = changed, Resolved = resolved,
                Stages = new Dictionary<string,string> { ["FILE_DEPLOY"] = fileStage, ["CONFIGURE"] = "SKIPPED",
                    ["START"] = startStage, ["HEALTH"] = "SKIPPED", ["COMMIT"] = "SKIPPED" },
                Observations = new[] { intent }
            });
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return (bool)initialJournalPolicy.Invoke(null, new object[] { document.RootElement, initialIntent })!;
        }
        Check(QualifiesInitialJournal(false, false, "SKIPPED", "SKIPPED", initialIntent), "empty initial retry pre-transfer journal eligible");
        Check(!QualifiesInitialJournal(true, false, "SKIPPED", "SKIPPED", initialIntent), "changed payload cannot use initial retry");
        Check(!QualifiesInitialJournal(false, true, "SKIPPED", "SKIPPED", initialIntent), "resolved journal cannot use initial retry");
        Check(!QualifiesInitialJournal(false, false, "RUNNING", "SKIPPED", initialIntent), "started transfer cannot use initial retry");
        Check(!QualifiesInitialJournal(false, false, "SKIPPED", "PASS", initialIntent), "started application cannot use initial retry");
        Check(!QualifiesInitialJournal(false, false, "SKIPPED", "SKIPPED", "other target"), "different initial intent cannot use initial retry");
        var keyringPath = typeof(DeploymentService).GetMethod("ResolveWindowsKeyringDefault", BindingFlags.Static | BindingFlags.NonPublic)!;
        var common = Path.Combine(sandbox, "common-data");
        Check((string)keyringPath.Invoke(null, new object[] { common, "NSPOffice/DataProtectionKeys" })! ==
            Path.Combine(common, "NSPOffice", "DataProtectionKeys"), "explicit Windows fallback resolves without changing keyring identity");
        bool RejectKeyring(string relative)
        {
            try { _ = keyringPath.Invoke(null, new object[] { common, relative }); return false; }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException) { return true; }
        }
        Check(RejectKeyring("../keys") && RejectKeyring("NSPOffice/../keys"), "Windows fallback rejects traversal");
        var dedicated = typeof(DeploymentService).GetMethod("IsDedicatedDefaultKeyring", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check((bool)dedicated.Invoke(null, new object[] { "NSP Office", "NSPOffice/DataProtectionKeys" })! &&
            !(bool)dedicated.Invoke(null, new object[] { "NSP Office", "Other/DataProtectionKeys" })!, "empty ACL repair scope is project-specific");
        var failedInitial = typeof(IisDeploymentAttempt).GetMethod("IsFailedInitialStartupJournal", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool FailedJournal(string health, bool resolved)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
            {
                RequiresFullRedeploy = true, MutationStarted = true, FilesChanged = true, Resolved = resolved,
                Recovery = "AUTOMATIC_ROLLBACK_OFF / FILES_AND_RECOVERY_EVIDENCE_RETAINED / RETRY_REQUIRED",
                Stages = new Dictionary<string, string> { ["BUILD"]="PASS", ["STOP"]="PASS", ["FILE_DEPLOY"]="PASS",
                    ["CONFIGURE"]="PASS", ["START"]="PASS", ["HEALTH"]=health, ["COMMIT"]="SKIPPED" },
                Observations = new[] { "INITIAL_EMPTY_RECOVERY_VERIFIED siteId=1; backup policy unchanged" }
            }));
            object[] args = { doc.RootElement, 0L };
            return (bool)failedInitial.Invoke(null, args)! && (long)args[1] == 1;
        }
        Check(FailedJournal("FAILED",false) && !FailedJournal("PASS",false) &&
            !FailedJournal("FAILED",true), "failed initial startup accepts only unresolved completed transfer and failed health");
        var emptyPolicy = typeof(DeploymentService).GetMethod("IsExistingEmptyInitialRecoveryFolder", BindingFlags.Static | BindingFlags.NonPublic)!;
        var emptyTarget = Path.Combine(sandbox, "initial-empty");
        Check(!(bool)emptyPolicy.Invoke(null, new object[] { emptyTarget })!, "missing folder is not verified empty");
        Directory.CreateDirectory(emptyTarget);
        Check((bool)emptyPolicy.Invoke(null, new object[] { emptyTarget })!, "existing empty folder eligible");
        File.WriteAllText(Path.Combine(emptyTarget, "unexpected.txt"), "preserve");
        Check(!(bool)emptyPolicy.Invoke(null, new object[] { emptyTarget })!, "unexpected file blocks initial retry");
        var runtimePolicy = typeof(DeploymentService).GetMethod("ShouldVerifyRuntime", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool RequiresRuntime(params bool[] inputs) => (bool)runtimePolicy.Invoke(null, inputs.Cast<object>().ToArray())!;
        Check(!new DeploymentManagerSettings().AdvancedHealthCheck && !RequiresRuntime(false, false, false, false, false, false),
            "ordinary existing Core deployment defaults to no advanced runtime probes");
        for (var option = 0; option < 6; option++)
        {
            var inputs = new bool[6]; inputs[option] = true;
            Check(RequiresRuntime(inputs), "enabled health or required contract keeps runtime verification: " + option);
        }
        using (var retry = new IisDeploymentAttempt(locks, journals, targets, "verified", _ => { }, allowFullRedeployRecovery: true))
        {
            retry.BeginMutation();
            Refuses(retry.ConfirmVerifiedRedeploy, "health and commit evidence required");
            retry.Stage("HEALTH", "NOT_VERIFIED");
            retry.Stage("COMMIT", "PASS");
            Refuses(retry.ConfirmVerifiedRedeploy, "runtime NOT_VERIFIED never resolves a recovery attempt");
            var authorizeUnchecked=typeof(IisDeploymentAttempt).GetMethod("AuthorizeUnverifiedRuntimeCompletion",BindingFlags.Instance|BindingFlags.NonPublic)!;
            Refuses(()=>authorizeUnchecked.Invoke(retry,null),"recovery cannot authorize no-HTTP completion");
            retry.Stage("HEALTH", "PASS");
            retry.Stage("COMMIT", "PASS");
            retry.ConfirmVerifiedRedeploy();
            retry.Resolve();
            Check(retry.Resolved && retry.RecoveryMarkersClearedForCleanup(), "verified recovery resolves markers");
        }
        Check(markers.All(x => !File.Exists(x)) && File.Exists(Path.Combine(journals, "prior.json")), "only markers cleared; historical journal retained");
        using (var repeat = new IisDeploymentAttempt(locks, journals, targets, "repeat", _ => { }, allowFullRedeployRecovery: true))
            Check(!repeat.RequiresFullRedeploy, "repeated deployment after resolved recovery");

        using (var legacy = new IisDeploymentAttempt(locks, journals, targets, "legacy", _ => { })) legacy.BeginMutation();
        var legacyPath = Path.Combine(journals, "legacy.json");
        var legacyJson = JsonNode.Parse(File.ReadAllText(legacyPath))!.AsObject();
        legacyJson.Remove("TargetKeys"); legacyJson.Remove("ContentRoot");
        File.WriteAllText(legacyPath, legacyJson.ToJsonString());
        using (var legacyRetry = new IisDeploymentAttempt(locks, journals, targets, "legacy-retry", _ => { }, allowFullRedeployRecovery: true))
            Check(legacyRetry.RequiresFullRedeploy, "complete exact legacy marker set accepted");

        Check(DeploymentService.MatchesHttpBinding("http/*:80:", 80, ""), "HTTP port 80 without certificate");
        Check(DeploymentService.MatchesHttpBinding("https/*:443:,http/*:8080:internal.test", 8080, "internal.test"), "selected HTTP port and host");
        Check(!DeploymentService.MatchesHttpBinding("https/*:443:", 80, ""), "HTTPS-only binding not accepted as HTTP");
        Check(!DeploymentService.MatchesHttpBinding("http/*:80:another.test", 80, "internal.test"), "foreign host not accepted");
        Check(DeploymentService.IsHttpProtocolMismatch(307, new Uri("https://localhost/health"), ""), "HTTPS redirect classified");
        Check(DeploymentService.IsHttpProtocolMismatch(403, null, "403.4 SSL required"), "IIS SSL requirement classified");
        Check(DeploymentService.IsHttpProtocolMismatch(400, null, "{\"code\":\"HTTPS_REQUIRED\"}"), "application HTTPS requirement classified");
        Check(!DeploymentService.IsHttpProtocolMismatch(200, null, "OK"), "plain HTTP success not misclassified");

        var runner = new CommandRunner();
        var engine = new DeploymentService(runner, new SqlServerService(runner, new PrerequisiteService(runner)), new AppDataService());
        var previous = Path.Combine(sandbox, "previous");
        var prepared = Path.Combine(sandbox, "prepared");
        Directory.CreateDirectory(prepared);
        foreach (var name in new[] { "Data", "Attachments", "custom-records" })
        {
            Directory.CreateDirectory(Path.Combine(previous, name));
            File.WriteAllText(Path.Combine(previous, name, "record.bin"), "original-" + name);
        }
        var profile = new DeploymentProfile { PreserveProductionDirectories = ["custom-records"] };
        var preserve = typeof(DeploymentService).GetMethod("PreservePersistentDirectories", BindingFlags.Instance | BindingFlags.NonPublic)!;
        preserve.Invoke(engine, [profile, previous, prepared, CancellationToken.None]);
        Check(new[] { "Data", "Attachments", "custom-records" }.All(name =>
            File.ReadAllText(Path.Combine(previous, name, "record.bin")) == File.ReadAllText(Path.Combine(prepared, name, "record.bin"))),
            "old data and attachments preserved byte-for-byte");
        Directory.CreateDirectory(Path.Combine(previous, "wwwroot", "Uploads"));
        Refuses(() => preserve.Invoke(engine, [profile, previous, prepared, CancellationToken.None]),
            "mutable frontend-overlapping data fails closed");

        var pool = new SecurityIdentifier("S-1-5-82-100-200-300-400-500");
        var acl = new DirectorySecurity();
        acl.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.Modify, AccessControlType.Allow));
        var inspect = typeof(DeploymentService).GetMethod("RequirePoolModify", BindingFlags.Static | BindingFlags.NonPublic)!;
        inspect.Invoke(null, [acl, pool]);
        Check(true, "private intended AppPool ACL accepted");
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadData, AccessControlType.Allow));
        Refuses(() => inspect.Invoke(null, [acl, pool]), "Everyone read access rejected");
        // V387: pure ACL planning with synthetic SIDs, no operational keyring.
        var repair = typeof(DeploymentService).GetMethod("RepairDedicatedKeyringAcl", BindingFlags.Static | BindingFlags.NonPublic)!;
        var ownerSid = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var broadSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var populatedAcl = new FileSecurity();
        populatedAcl.AddAccessRule(new FileSystemAccessRule(ownerSid, FileSystemRights.Read, AccessControlType.Allow));
        populatedAcl.AddAccessRule(new FileSystemAccessRule(broadSid, FileSystemRights.Read, AccessControlType.Allow));
        var changes = (string[])repair.Invoke(null, [populatedAcl, pool, false])!;
        Check(changes.Length == 1 && changes[0].Contains(broadSid.Value) && populatedAcl.AreAccessRulesProtected,
            "populated key file ACL removes only public allowance and protects inheritance");
        inspect.Invoke(null, [populatedAcl, pool]);
        Check(populatedAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Any(x => x.IdentityReference.Equals(ownerSid) && (x.FileSystemRights & FileSystemRights.Read) == FileSystemRights.Read),
            "private existing principal retained");
        var inherited = new DirectorySecurity();
        var raw = new RawSecurityDescriptor("D:AI(A;OICIID;0x1200a9;;;BU)(A;OICIID;FA;;;SY)");
        var rawBytes = new byte[raw.BinaryLength];
        raw.GetBinaryForm(rawBytes, 0);
        inherited.SetSecurityDescriptorBinaryForm(rawBytes, AccessControlSections.Access);
        Check(((string[])repair.Invoke(null, [inherited, pool, true])!).Length == 1 && inherited.AreAccessRulesProtected,
            "inherited broad ACE narrowed without removing private system grant");
        inspect.Invoke(null, [inherited, pool]);
        var foreign = new FileSecurity();
        foreign.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-82-101-201-301-401-501"), FileSystemRights.Read, AccessControlType.Allow));
        Refuses(() => repair.Invoke(null, [foreign, pool, false]), "foreign pool ACL is never revoked automatically");
        var denied = new DirectorySecurity();
        denied.AddAccessRule(new FileSystemAccessRule(broadSid, FileSystemRights.Read, AccessControlType.Deny));
        Refuses(() => repair.Invoke(null, [denied, pool, true]), "broad deny is not silently overridden");
        var resumedId = typeof(DeploymentService).GetMethod("ReadInitialRetrySiteId", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check((long)resumedId.Invoke(null, new object[] { new[] { "FAILED_INITIAL_STARTUP_RETRY_VERIFIED siteId=42" } })! == 42,
            "V386 pending transfer retains recorded initial IIS identity");
        Refuses(() => resumedId.Invoke(null, new object[] { new[] { "FAILED_INITIAL_STARTUP_RETRY_VERIFIED siteId=42",
            "FAILED_INITIAL_STARTUP_RETRY_VERIFIED siteId=43" } }), "conflicting initial site IDs fail closed");
        // Generic recovery primitives, isolated from production IIS/SQL.
        var backupSource=Path.Combine(sandbox,"backup-source");
        var backupTarget=Path.Combine(sandbox,"backup-target");
        Directory.CreateDirectory(Path.Combine(backupSource,"empty"));
        File.WriteAllText(Path.Combine(backupSource,"record.bin"),"original");
        var approved=BackupIntegrity.Capture(backupSource);
        BackupIntegrity.CopyNewTree(backupSource,backupTarget);
        BackupIntegrity.Verify(backupTarget,approved);
        Check(Directory.Exists(Path.Combine(backupTarget,"empty")),"new-tree backup preserves empty directories");
        Refuses(()=>BackupIntegrity.CopyNewTree(backupSource,backupTarget),"existing recovery destination refused");
        File.WriteAllText(Path.Combine(backupSource,"record.bin"),"tampered");
        Refuses(()=>BackupIntegrity.Verify(backupSource,approved),"changed backup cannot be rebaselined as approved");
        Check(File.ReadAllText(Path.Combine(backupTarget,"record.bin"))=="original","approved copied payload unchanged");

        var receiptPath=Path.Combine(sandbox,"receipt.json");
        var receiptModel=new BackupIntegrity.Manifest(Guid.NewGuid().ToString("N"),"fixture",backupTarget,approved);
        File.WriteAllText(receiptPath,System.Text.Json.JsonSerializer.Serialize(receiptModel));
        var receiptHash=WorkspaceSynchronizer.Hash(receiptPath);
        var receiptType=typeof(DeploymentService).Assembly.GetType("GenericWeb.DeploymentManager.Services.RecoveryReceiptLease`1")!
            .MakeGenericType(typeof(BackupIntegrity.Manifest));
        var openReceipt=receiptType.GetMethod("Open",BindingFlags.Static|BindingFlags.NonPublic)!;
        using(var held=(IDisposable)openReceipt.Invoke(null,[receiptPath,receiptHash])!)
        {
            Refuses(()=>File.WriteAllText(receiptPath,"changed"),"approved receipt locked against overwrite");
            Refuses(()=>File.Delete(receiptPath),"approved receipt locked against deletion");
        }
        File.AppendAllText(receiptPath," ");
        Refuses(()=>openReceipt.Invoke(null,[receiptPath,receiptHash]),"changed receipt SHA rejected");
        File.WriteAllText(receiptPath,"{\"Id\":\"one\",\"id\":\"two\"}");
        Refuses(()=>openReceipt.Invoke(null,[receiptPath,null]),"duplicate case-insensitive receipt fields rejected");

        var database=Path.Combine(sandbox,"generic.db");
        using(var compressed=new MemoryStream(Convert.FromBase64String("H4sIAAAAAAAC/wsO9MksSVVIyy/KTSxRMGZgYmBkZHBQUGBgYGCGYhhgAmIWJD4jA2HAzKBXVcgL0szoz8C4G0gMb5DFxC4uLs7YaFySmJSTmpyRmZMCJpidg1wdQ1wVQhydfFwVwEIamSkKnn4hru6uQQoBQZ6+jkGRCt6ukToKBYlFqXkl8UjSQa5urkGufs6uwVBJoF5NTWdGNnFJScZksFUQcQjJhGIZXAc22zRBccPI+IcBiEbBCANMjEwMkPj/zQBEo2BkAWZGZgZOAArI4UwABgAA")))
        using(var gzip=new System.IO.Compression.GZipStream(compressed,System.IO.Compression.CompressionMode.Decompress))
        using(var output=new FileStream(database,FileMode.CreateNew))
            gzip.CopyTo(output);
        var databaseHash=WorkspaceSynchronizer.Hash(database);
        SqliteSnapshotIntegrity.Verify(database);
        Check(WorkspaceSynchronizer.Hash(database)==databaseHash,"generic native SQLite verification preserves bytes");
        var sqliteCopy=Path.Combine(sandbox,"generic-copy.db");
        RecoveryPointContract.CopyExclusiveFileDatabase(database,sqliteCopy,"SQLite");
        Check(WorkspaceSynchronizer.Hash(sqliteCopy)==databaseHash,"generic cold SQLite copy verified");
        var badDatabase=Path.Combine(sandbox,"corrupt.db");
        var damaged=File.ReadAllBytes(database);damaged[100]=255;File.WriteAllBytes(badDatabase,damaged);
        Refuses(()=>SqliteSnapshotIntegrity.Verify(badDatabase),"SQLite corrupt page rejected despite valid header");
        File.WriteAllText(database+"-wal","synthetic");
        Refuses(()=>SqliteSnapshotIntegrity.Verify(database),"SQLite WAL sidecar blocks cold verification");
        Check(File.ReadAllText(database+"-wal")=="synthetic","SQLite sidecar preserved");
        File.Delete(database+"-wal");
        // V341: database-only contract is independent of coordinated recovery.
        var onlineBase=Path.Combine(sandbox,"online-project");
        var dbRoot=Path.Combine(onlineBase,"database");
        Directory.CreateDirectory(dbRoot);
        var live=Path.Combine(dbRoot,"live.db");
        File.Copy(database,live);
        var onlineProfile=new DeploymentProfile
        {
            ApplicationName="GenericSqliteFixture",SiteName="GenericSqliteFixture",AppPoolName="GenericSqliteFixture",
            HostingRoot=Path.Combine(onlineBase,"host"),DeploymentRoot=Path.Combine(onlineBase,"deployment"),
            BackupRoot=Path.Combine(onlineBase,"backup"),SourceFolder="",ReadyPublishFolder="",
            WorkspaceRoot=Path.Combine(onlineBase,"workspace"),DeploymentRepositoryFolder=Path.Combine(onlineBase,"repository"),
            InstallerCacheFolder=Path.Combine(onlineBase,"installers"),DataProtectionKeyRingPath="",
            DatabaseMode=DatabaseContract.Local,DatabaseProvider="SQLite",ConnectionStringName="Fixture",
            DatabaseName="",SqlInstance="",DatabaseFilePath=live,DatabaseCreationPolicy="Application initializes"
        };
        var onlineRoot=SqliteOnlineBackupContract.Root(onlineProfile);
        Check(onlineRoot!=RecoveryPointContract.Root(onlineProfile)&&
            SqliteOnlineBackupContract.DrillRoot(onlineProfile)!=RecoveryPointContract.DrillRoot(onlineProfile),
            "online database-only backup and drill roots are independent");
        var onlineFolder=Path.Combine(onlineRoot,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(onlineFolder);
        var onlineFile=Path.Combine(onlineFolder,SqliteOnlineBackupContract.SnapshotName);
        RecoveryPointContract.CopyExclusiveFileDatabase(live,onlineFile,"SQLite");
        var onlineContract=typeof(SqliteOnlineBackupContract);
        var identityMethod=onlineContract.GetMethod("VerifyIdentity",BindingFlags.Static|BindingFlags.NonPublic)!;
        var payloadMethod=onlineContract.GetMethod("VerifyPayload",BindingFlags.Static|BindingFlags.NonPublic)!;
        var onlineManifest=new SqliteOnlineBackupManifest(1,SqliteOnlineBackupContract.Kind,Path.GetFileName(onlineFolder),
            DateTimeOffset.UtcNow,onlineProfile.ApplicationName,onlineProfile.SiteName,onlineProfile.AppPoolName,
            RecoveryPointContract.DatabaseBinding(onlineProfile),live,SqliteOnlineBackupContract.SnapshotName,
            new FileInfo(onlineFile).Length,WorkspaceSynchronizer.Hash(onlineFile));
        Refuses(()=>payloadMethod.Invoke(null,[onlineProfile,onlineFolder,onlineManifest,CancellationToken.None]),"database-only incomplete folder rejected");
        File.WriteAllText(Path.Combine(onlineFolder,SqliteOnlineBackupContract.ManifestName),System.Text.Json.JsonSerializer.Serialize(onlineManifest));
        payloadMethod.Invoke(null,[onlineProfile,onlineFolder,onlineManifest,CancellationToken.None]);
        Check(true,"database-only completed snapshot verified");
        Refuses(()=>identityMethod.Invoke(null,[onlineProfile,onlineFolder,onlineManifest with{Kind="RECOVERY_POINT"}]),"coordinated receipt cannot authorize online restore");
        Refuses(()=>identityMethod.Invoke(null,[onlineProfile,onlineFolder,onlineManifest with{DatabaseBinding="foreign"}]),"database-only foreign database binding rejected");
        Refuses(()=>SqliteOnlineBackupContract.RequireFolder(onlineProfile,Path.Combine(RecoveryPointContract.Root(onlineProfile),Guid.NewGuid().ToString("N"))),
            "coordinated recovery folder cannot become database-only backup");
        var extra=Path.Combine(onlineFolder,"extra.bin");File.WriteAllText(extra,"extra");
        Refuses(()=>payloadMethod.Invoke(null,[onlineProfile,onlineFolder,onlineManifest,CancellationToken.None]),"extra file blocks database-only restore");
        File.Delete(extra);
        File.AppendAllText(onlineFile,"tampered");
        Refuses(()=>payloadMethod.Invoke(null,[onlineProfile,onlineFolder,onlineManifest,CancellationToken.None]),"tampered database-only payload rejected");
        Check(WorkspaceSynchronizer.Hash(live)==databaseHash,"live fixture unchanged by database-only checks");
        // V342: the real generic rollback preparation primitive (no IIS).
        var rollbackLive=Path.Combine(sandbox,"rollback-live");
        var rollbackBackup=Path.Combine(sandbox,"rollback-backup");
        var rollbackPrepared=Path.Combine(sandbox,"rollback-prepared");
        foreach(var dir in new[]{rollbackLive,rollbackBackup})
        {
            Directory.CreateDirectory(Path.Combine(dir,"Data"));
            File.WriteAllText(Path.Combine(dir,"Data","record"),dir==rollbackLive?"current":"old");
            File.WriteAllText(Path.Combine(dir,"appsettings.json"),dir==rollbackLive?"current settings":"old settings");
            File.WriteAllText(Path.Combine(dir,"release.dll"),dir==rollbackLive?"current binary":"old binary");
            File.WriteAllText(Path.Combine(dir,"top-level.sqlite"),dir==rollbackLive?"live bytes":"snapshot bytes");
            File.WriteAllText(Path.Combine(dir,"catalog.store"),dir==rollbackLive?"live custom data":"snapshot custom data");
            File.WriteAllText(Path.Combine(dir,"top-level.sqlite-wal"),dir==rollbackLive?"live WAL fixture":"snapshot WAL fixture");
        }
        File.WriteAllText(Path.Combine(rollbackLive,"Data","new"),"new data");
        var rollbackInventory=BackupIntegrity.Capture(rollbackBackup);
        BackupIntegrity.Complete(rollbackBackup,"Fixture",rollbackLive,rollbackInventory);
        var pinned=BackupIntegrity.PrepareVerifiedCopy(rollbackBackup,rollbackPrepared,"Fixture",rollbackLive);
        BackupIntegrity.Verify(rollbackPrepared,pinned.Inventory);
        Check(true,"manual rollback verified copy prepared before IIS stop");
        Refuses(()=>BackupIntegrity.PrepareVerifiedCopy(rollbackBackup,rollbackPrepared,"Fixture",rollbackLive),"existing prepared rollback refused");
        var beforeRollback=BackupIntegrity.Capture(rollbackLive);
        var preserveRollback=typeof(DeploymentService).GetMethod("PreserveRollbackPersistentData",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var rollbackProfile=new DeploymentProfile{PreserveProductionFiles=["appsettings.json"],
            DatabaseFilePath=Path.Combine(rollbackLive,"catalog.store")};
        preserveRollback.Invoke(engine,[rollbackProfile,rollbackLive,rollbackPrepared,CancellationToken.None]);
        BackupIntegrity.Verify(Path.Combine(rollbackPrepared,"Data"),BackupIntegrity.Capture(Path.Combine(rollbackLive,"Data")));
        Check(File.ReadAllText(Path.Combine(rollbackPrepared,"appsettings.json"))=="current settings","current configuration survives rollback");
        Check(File.ReadAllText(Path.Combine(rollbackPrepared,"release.dll"))=="old binary","old release executable remains unchanged");
        Check(File.ReadAllText(Path.Combine(rollbackPrepared,"top-level.sqlite"))=="live bytes" &&
            File.ReadAllText(Path.Combine(rollbackPrepared,"top-level.sqlite-wal"))=="live WAL fixture" &&
            File.ReadAllText(Path.Combine(rollbackPrepared,"catalog.store"))=="live custom data",
            "root data is protected without duplicating it in the explicit PreserveProductionFiles list");
        var staleRootFile=Path.Combine(sandbox,"rollback-stale-root-file");
        BackupIntegrity.CopyNewTree(rollbackBackup,staleRootFile);
        File.WriteAllText(Path.Combine(staleRootFile,"old-removed.sqlite"),"historical-only fixture");
        var staleRootInventory=BackupIntegrity.Capture(staleRootFile);
        Refuses(()=>preserveRollback.Invoke(engine,[rollbackProfile,rollbackLive,staleRootFile,CancellationToken.None]),
            "automatic shared gate refuses historical-only root database before writes");
        BackupIntegrity.Verify(staleRootFile,staleRootInventory);
        BackupIntegrity.Verify(rollbackLive,beforeRollback);BackupIntegrity.Verify(rollbackBackup,rollbackInventory);
        Check(true,"live and historical backup unchanged during preparation");
        var stale=Path.Combine(sandbox,"rollback-stale");
        BackupIntegrity.CopyNewTree(rollbackBackup,stale);
        File.WriteAllText(Path.Combine(stale,"Data","deleted"),"old deleted row");
        var staleInventory=BackupIntegrity.Capture(stale);
        Refuses(()=>preserveRollback.Invoke(engine,[rollbackProfile,rollbackLive,stale,CancellationToken.None]),"historical-only data rejected before rollback");
        BackupIntegrity.Verify(stale,staleInventory);
        Check(true,"rejected rollback did not modify prepared copy");
        var staleSettings=Path.Combine(sandbox,"rollback-stale-settings");
        BackupIntegrity.CopyNewTree(rollbackBackup,staleSettings);
        File.Delete(Path.Combine(rollbackLive,"appsettings.json"));
        Refuses(()=>preserveRollback.Invoke(engine,[rollbackProfile,rollbackLive,staleSettings,CancellationToken.None]),"deleted production configuration not resurrected");
        var fakeIis=new IisSafety((_,_)=>Task.FromResult(new CommandResult(0,"42","")),_=>{});
        Check(fakeIis.SiteIdAsync("Fixture",CancellationToken.None).GetAwaiter().GetResult()==42,"numeric site identity parsed");
        var invalidIis=new IisSafety((_,_)=>Task.FromResult(new CommandResult(0,"42\n43","")),_=>{});
        Refuses(()=>invalidIis.SiteIdAsync("Fixture",CancellationToken.None).GetAwaiter().GetResult(),"ambiguous site identity refused");
        const string siteInventory = "<appcmd><SITE SITE.NAME=\"Fixture\" SITE.ID=\"42\" state=\"Stopped\" bindings=\"http/*:8080:\" /></appcmd>";
        var observationCalls = new List<string>();
        IisSafety ObservationRunner(string xml, string apps = "Fixture/", string poolState = "Stopped",
            int siteExit = 0, string siteError = "")
            => new((command, _) =>
            {
                observationCalls.Add(command);
                return Task.FromResult(command switch
                {
                    "list site /xml" => new CommandResult(siteExit, xml, siteError),
                    "list app /apppool.name:\"FixturePool\" /text:app.name" => new CommandResult(0, apps, ""),
                    "list apppool /name:\"FixturePool\" /text:state" => new CommandResult(0, poolState, ""),
                    _ => throw new InvalidOperationException("Unexpected IIS command: " + command)
                });
            }, _ => { });
        var observation = ObservationRunner(siteInventory).ObserveExclusiveAsync("Fixture", "FixturePool", CancellationToken.None).GetAwaiter().GetResult();
        Check(observation.SiteId == 42 && observation.Site == "Stopped" && observation.Pool == "Stopped" &&
            observation.Bindings == "http/*:8080:" && observationCalls.Count == 3, "one fresh site XML and exact pool membership/state: three read commands");
        _ = ObservationRunner(siteInventory.Replace("Stopped", "Started"), poolState: "Started")
            .ObserveExclusiveAsync("Fixture", "FixturePool", CancellationToken.None).GetAwaiter().GetResult();
        Check(observationCalls.Count == 6, "new boundary rereads all three observations");
        void RejectObservation(IisSafety safety, string name) => Refuses(() =>
            safety.ObserveExclusiveAsync("Fixture", "FixturePool", CancellationToken.None).GetAwaiter().GetResult(), name);
        RejectObservation(ObservationRunner(siteInventory, "Fixture/\nOther/"), "shared pool refused");
        RejectObservation(ObservationRunner(siteInventory, "Other/"), "wrong root pool refused");
        RejectObservation(ObservationRunner(siteInventory, ""), "missing root membership refused");
        RejectObservation(ObservationRunner(siteInventory.Replace("SITE.ID=\"42\"", "SITE.ID=\"0\"")), "invalid site id refused");
        RejectObservation(ObservationRunner(siteInventory.Replace("Stopped", "Starting")), "transitional site refused");
        RejectObservation(ObservationRunner(siteInventory, poolState: "Stopping"), "transitional pool refused");
        RejectObservation(ObservationRunner("<appcmd />"), "missing site refused");
        RejectObservation(ObservationRunner(siteInventory.Replace("</appcmd>", "<SITE SITE.NAME=\"Fixture\" SITE.ID=\"43\" state=\"Stopped\" bindings=\"http/*:80:\" /></appcmd>")), "duplicate site refused");
        RejectObservation(ObservationRunner("[... earlier process output omitted" + siteInventory), "truncated inventory refused");
        RejectObservation(ObservationRunner(siteInventory, siteExit: 5), "inventory exit failure refused");
        RejectObservation(ObservationRunner(siteInventory, siteError: "access denied"), "inventory stderr refused");

        var receiptType = typeof(DeploymentService).Assembly.GetType("GenericWeb.DeploymentManager.Services.InitialIisCommandEvidence")!;
        var readback = receiptType.GetMethod("RequireAutostartReadback", BindingFlags.Static | BindingFlags.NonPublic)!;
        void RequireReadback(string output, string op) =>
            readback.Invoke(null, new object[] { new CommandResult(0, output, ""), op });
        RequireReadback("GWD_IIS_AUTOSTART_VERIFIED=enabled\nGWD_IIS_SITE_ID=42", "enable");
        RequireReadback("GWD_IIS_AUTOSTART_VERIFIED=disabled\nGWD_IIS_SITE_ID=42", "disable");
        Check(true, "both exact post-commit autostart receipts accepted");
        Refuses(() => RequireReadback("GWD_IIS_SITE_ID=42", "enable"), "site ID alone cannot authorize autostart");
        Refuses(() => RequireReadback("GWD_IIS_AUTOSTART_VERIFIED=disabled", "enable"), "wrong post-commit flag refused");
        Refuses(() => RequireReadback("GWD_IIS_AUTOSTART_VERIFIED=enabled\nGWD_IIS_AUTOSTART_VERIFIED=enabled", "enable"), "duplicate readback refused");

        var traceType = typeof(DeploymentService).Assembly.GetType("GenericWeb.DeploymentManager.Services.ActivationPreparationTrace")!;
        var traceCtor = traceType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(Action<string>), typeof(string), typeof(string) }, null)!;
        var traceNext = traceType.GetMethod("Next", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var traceComplete = traceType.GetMethod("Complete", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var timings = new List<string>();
        IDisposable Trace() => (IDisposable)traceCtor.Invoke(new object[] { (Action<string>)timings.Add, "FIXTURE", "FIRST" });
        using (var trace = Trace())
        {
            traceNext.Invoke(trace, new object[] { "SECOND" });
            traceComplete.Invoke(trace, null);
        }
        Check(timings.Count == 5 && timings[0].Contains("FIRST; state=RUNNING") &&
            timings[1].Contains("FIRST; state=PASS") && timings[2].Contains("SECOND; state=RUNNING") &&
            timings[3].Contains("SECOND; state=PASS") && timings[4].Contains("TOTAL; state=PASS"),
            "activation timing reports each completed phase and total");
        timings.Clear();
        using (var trace = Trace()) { }
        Check(timings.Count == 3 && timings[1].Contains("FIRST; state=INCOMPLETE") &&
            timings[2].Contains("TOTAL; state=INCOMPLETE"), "interrupted activation timing never reports success");

        using (var timedAttempt = new IisDeploymentAttempt(locks, journals, ["site:timing-only"], "timing-only", _ => { }))
        {
            timedAttempt.Stage("PREFLIGHT", "RUNNING");
            Thread.Sleep(10);
            timedAttempt.Stage("PREFLIGHT", "PASS");
            timedAttempt.Stage("PREFLIGHT", "RUNNING");
            Thread.Sleep(10);
            timedAttempt.Stage("PREFLIGHT", "PASS");
            timedAttempt.Stage("START", "RUNNING");
            timedAttempt.Stage("START", "RUNNING");
            timedAttempt.Stage("START", "PASS");
            timedAttempt.Stage("COMMIT", "ROLLED_BACK");
            timedAttempt.Stage("BACKUP", "SKIPPED");
            using var timingJson = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(journals, "timing-only.json")));
            var timingRoot = timingJson.RootElement;
            var timingRows = timingRoot.GetProperty("StageTimings").EnumerateArray().ToArray();
            var preflights = timingRows.Where(row => row.GetProperty("Name").GetString() == "PREFLIGHT").ToArray();
            Check(preflights.Length == 2 && preflights.All(row => row.GetProperty("ElapsedMilliseconds").GetDouble() > 0),
                "both preflight occurrences retained");
            Check(Math.Abs(timingRoot.GetProperty("DurationMs").GetProperty("PREFLIGHT").GetDouble() -
                preflights.Sum(row => row.GetProperty("ElapsedMilliseconds").GetDouble())) < 0.0001,
                "preflight total is sum, not last duration");
            Check(timingRows.Any(row => row.GetProperty("Status").GetString() == "SUPERSEDED_WITHOUT_COMPLETION"),
                "superseded RUNNING remains a diagnostic observation");
            Check(!timingRoot.GetProperty("DurationMs").TryGetProperty("COMMIT", out _) &&
                timingRows.Single(row => row.GetProperty("Name").GetString() == "COMMIT").GetProperty("ElapsedMilliseconds").ValueKind
                    == System.Text.Json.JsonValueKind.Null, "unmatched terminal event is unknown, not a repeated duration");
            Check(timingRoot.GetProperty("DurationMs").GetProperty("BACKUP").GetDouble() == 0,
                "untimed skipped stage is zero");
            Check(timingRoot.GetProperty("Stages").GetProperty("PREFLIGHT").GetString() == "PASS",
                "latest safety state remains separate from timing history");
        }
        var classifyReadOnly = typeof(DeploymentService).GetMethod("MinimalTransferIsReadOnly", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool ReadOnly(bool exists, string? prior, string expected, bool preserved) =>
            (bool)classifyReadOnly.Invoke(null, new object?[] { exists, prior, expected, preserved })!;
        Check(ReadOnly(true, "same", "same", false) && ReadOnly(true, "old", "new", true),
            "unchanged or explicitly preserved existing entries are read-only");
        Check(!ReadOnly(true, "old", "new", false) && !ReadOnly(false, null, "new", true),
            "changed and missing files always require write guard");
        var hashReaderType = typeof(WorkspaceSynchronizer).GetNestedType("SequentialHashReader", BindingFlags.NonPublic)!;
        var hashRead = hashReaderType.GetMethod("Read", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hashA = Path.Combine(sandbox, "aud08-a.bin");
        var hashB = Path.Combine(sandbox, "aud08-b.bin");
        File.WriteAllText(hashA, "first");
        File.WriteAllText(hashB, "other");
        using (var reader = (IDisposable)Activator.CreateInstance(hashReaderType, nonPublic: true)!)
        {
            string ReadHash(string path) => (string)hashRead.Invoke(reader, new object[] { path, CancellationToken.None })!;
            var firstHash = ReadHash(hashA);
            Check(firstHash == WorkspaceSynchronizer.Hash(hashA) && ReadHash(hashB) == WorkspaceSynchronizer.Hash(hashB),
                "sequential scratch reuse preserves independent SHA256 values");
            var timestamp = File.GetLastWriteTimeUtc(hashA);
            File.WriteAllText(hashA, "later"); File.SetLastWriteTimeUtc(hashA, timestamp);
            Check(ReadHash(hashA) != firstHash && ReadHash(hashA) == WorkspaceSynchronizer.Hash(hashA),
                "same-size timestamp-preserved edit is freshly hashed");
            Refuses(() => ReadHash(Path.Combine(sandbox, "missing-aud08.bin")), "missing input invalidates hash reader");
            Refuses(() => ReadHash(hashB), "failed reader cannot hash another file");
        }

        var backupFormat = typeof(DeploymentService).GetMethod("FormatBackupCompletionEvidence", BindingFlags.Static | BindingFlags.NonPublic)!;
        string BackupStatus(params object[] values) => (string)backupFormat.Invoke(null, values)!;
        var offBackup = BackupStatus(false,false,false,false,false,false,false,false,false);
        Check(offBackup.Contains("APPLICATION_BACKUP_RECEIPT=OFF") && offBackup.Contains("RECOVERY_POINT_RECEIPT=OFF") &&
            offBackup.Contains("ROLLBACK_POLICY=OFF") && offBackup.Contains("RESTORE_DRILL=NOT_PERFORMED"),
            "disabled backup cannot claim retained recovery point");
        var partialBackup = BackupStatus(true,false,true,true,true,false,true,true,false);
        Check(partialBackup.Contains("APPLICATION_BACKUP_RECEIPT=REQUESTED_NOT_RECORDED") &&
            partialBackup.Contains("RECOVERY_POINT_RECEIPT=RECORDED") && partialBackup.Contains("DISPLACED_TREE=RECORDED"),
            "requested backup and distinct actual receipts remain distinguishable");
        const string privateReply = "synthetic SMTP password or recipient must never appear";
        var dns = new System.Net.Mail.SmtpException(privateReply,
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));
        var tls = new System.Net.Mail.SmtpException(privateReply, new System.Security.Authentication.AuthenticationException(privateReply));
        var refused = new System.Net.Mail.SmtpException(privateReply,
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
        Check(EmailNotificationService.FailureCategory(dns) == "SMTP_DNS_ERROR" &&
            EmailNotificationService.FailureCategory(tls) == "TLS_ERROR" &&
            EmailNotificationService.FailureCategory(refused) == "SMTP_CONNECTION_REFUSED", "nested SMTP transport errors retain typed category");
        var authentication = new System.Net.Mail.SmtpException((System.Net.Mail.SmtpStatusCode)535, privateReply);
        Check(EmailNotificationService.FailureCategory(authentication) == "SMTP_AUTH_OR_SECURITY_535" &&
            EmailNotificationService.FailureCategory(new System.Net.Mail.SmtpException(privateReply)) == "SMTP_TRANSPORT_UNCLASSIFIED",
            "SMTP auth reply is specific and unknown transport is not guessed");
        Check(EmailNotificationService.FailureCategory(new TimeoutException(privateReply)) == "SMTP_TIMEOUT" &&
            !EmailNotificationService.FailureAdvice(EmailNotificationService.FailureCategory(tls)).Contains(privateReply),
            "SMTP timeout and safe actionable advice contain no raw reply");

        using(var noMutation=new IisDeploymentAttempt(locks,journals,["site:completion-only"],"completion-only",_=>{}))
        {
            var requireCompletion=typeof(IisDeploymentAttempt).GetMethod("RequireCompletionEvidence",BindingFlags.Instance|BindingFlags.NonPublic)!;
            Refuses(()=>requireCompletion.Invoke(noMutation,[rollbackLive]),"unmutated attempt cannot publish deployment success");
            noMutation.Stage("HEALTH","NOT_VERIFIED");
            noMutation.Stage("COMMIT","PASS");
            Refuses(()=>requireCompletion.Invoke(noMutation,[rollbackLive]),"NOT_VERIFIED text alone cannot authorize success");
        }
        Console.WriteLine(count + " synthetic full-redeploy recovery checks. No real IIS, SQL or production data touched.");
    }
}
