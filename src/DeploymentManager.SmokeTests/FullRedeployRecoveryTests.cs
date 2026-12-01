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
        using (var retry = new IisDeploymentAttempt(locks, journals, targets, "verified", _ => { }, allowFullRedeployRecovery: true))
        {
            retry.BeginMutation();
            Refuses(retry.ConfirmVerifiedRedeploy, "health and commit evidence required");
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
        Console.WriteLine(count + " synthetic full-redeploy recovery checks. No real IIS, SQL or production data touched.");
    }
}
