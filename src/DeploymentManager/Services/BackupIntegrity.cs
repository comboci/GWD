using System.Security.Cryptography;

namespace GenericWeb.DeploymentManager.Services;

// Completion sidecars are outside the payload and are never inferred from folder age.
public static class BackupIntegrity
{
    public sealed record Manifest(string Id, string Project, string Target, Dictionary<string, string> Inventory);

    // Older shared-engine backups predate the CLI's project/id fields. Their
    // real attempt id and exact target are still mandatory; this compatibility
    // reader grants manual restore authority only, never automatic deletion.
    private sealed record StoredManifest(string? Id, string? Project, string Target,
        Dictionary<string, string> Inventory, string? AttemptId = null, string? RecoveryPointId = null);

    private static Manifest ReadCompatibleManifest(StoredManifest stored, string project, string target)
    {
        if (stored.RecoveryPointId is not null)
            throw new IOException("Resolve this application backup using its project recovery point.");
        var legacy = stored.Id is null && stored.Project is null;
        var manifest = legacy
            ? new Manifest(stored.AttemptId ?? "", project, stored.Target, stored.Inventory)
            : new Manifest(stored.Id ?? "", stored.Project ?? "", stored.Target, stored.Inventory);
        RequireIdentity(manifest, project, target);
        return manifest;
    }

    public static Dictionary<string, string> Capture(string root)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string directory)
        {
            DeploymentPathSafety.Normalize(directory);
            result.Add("D:" + Path.GetRelativePath(root, directory), "");
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                DeploymentPathSafety.Normalize(file);
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                result.Add("F:" + Path.GetRelativePath(root, file), Convert.ToHexString(SHA256.HashData(stream)));
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) Visit(child);
        }
        Visit(root);
        return result;
    }

    public static void Verify(string root, Dictionary<string, string> expected)
    {
        var actual = Capture(root);
        if (actual.Count != expected.Count || expected.Any(x => !actual.TryGetValue(x.Key, out var hash) || hash != x.Value))
            throw new IOException("Backup directory/SHA256 inventory mismatch: " + root);
    }

    // New-tree copies for recovery only. Never merge with or overwrite a
    // partially created destination; keep failures for inspection.
    public static void CopyNewTree(string source,string destination,CancellationToken ct=default,Action<string>? validateDestinationDirectory=null)
    {
        source=DeploymentPathSafety.Normalize(source);
        destination=DeploymentPathSafety.Normalize(destination);
        DeploymentPathSafety.RequireSeparate(source,destination);
        DeploymentPathSafety.RequirePlainTree(source);
        try{_=File.GetAttributes(destination);throw new IOException("Recovery destination already exists.");}
        catch(FileNotFoundException){}
        catch(DirectoryNotFoundException){}
        void Copy(string from,string to)
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(from);
            DeploymentPathSafety.Normalize(to);
            Directory.CreateDirectory(to);
            validateDestinationDirectory?.Invoke(to);
            foreach(var file in Directory.EnumerateFiles(from))
            {
                ct.ThrowIfCancellationRequested();
                DeploymentPathSafety.Normalize(file);
                var target=DeploymentPathSafety.RelativeFile(to,Path.GetFileName(file));
                using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                var buffer=new byte[128*1024];
                int n;
                while((n=input.Read(buffer,0,buffer.Length))>0)
                { ct.ThrowIfCancellationRequested();output.Write(buffer,0,n); }
                output.Flush(true);
            }
            foreach(var child in Directory.EnumerateDirectories(from))
                Copy(child,DeploymentPathSafety.RelativeFile(to,Path.GetFileName(child)));
        }
        Copy(source,destination);
    }

    public static void Complete(string backup, string project, string target, Dictionary<string, string> inventory)
    {
        DeploymentPathSafety.RequireSeparate(backup,target);
        Verify(backup,inventory);
        var manifest=new Manifest(Guid.NewGuid().ToString("N"),project,DeploymentPathSafety.RequireApplicationDirectory(target),inventory);
        RequireIdentity(manifest,project,target);
        RecoveryPointContract.WriteComplete(backup+".complete.json",manifest);
    }

    private static void RequireIdentity(Manifest manifest,string project,string target)
    {
        if (!Guid.TryParseExact(manifest.Id, "N", out _) || manifest.Inventory is null
            || !manifest.Inventory.TryGetValue("D:.",out var rootHash)||rootHash!=""
            || !string.Equals(manifest.Project, project, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(DeploymentPathSafety.RequireApplicationDirectory(manifest.Target), DeploymentPathSafety.RequireApplicationDirectory(target), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Backup ownership/completion metadata does not match the selected project and target.");
    }

    // A retention worker writes this external marker before its first deletion.
    // Even an interrupted or deferred retirement is not an ordinary restore candidate.
    public static bool IsRetiring(string backup)
    {
        try
        {
            var marker = DeploymentPathSafety.Normalize(backup + ".retiring.json");
            _ = File.GetAttributes(marker);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static void RequireNotRetiring(string backup)
    {
        if (IsRetiring(backup))
            throw new IOException("Application backup retirement is in progress or unresolved; inspect retention evidence before manual recovery.");
    }

    public static Manifest Require(string backup, string project, string target)
    {
        RequireNotRetiring(backup);
        DeploymentPathSafety.RequireSeparate(backup, target);
        using var receipt=RecoveryReceiptLease<StoredManifest>.Open(backup+".complete.json");
        var manifest=ReadCompatibleManifest(receipt.Value,project,target);
        Verify(backup, manifest.Inventory);
        RequireNotRetiring(backup);
        return manifest;
    }

    // Prepare from the same locked completion receipt and approved inventory.
    // No new baseline is inferred after the target is stopped or moved.
    public static Manifest PrepareVerifiedCopy(string backup,string prepared,string project,string target,CancellationToken ct=default)
    {
        RequireNotRetiring(backup);
        DeploymentPathSafety.RequireSeparate(backup,target);
        DeploymentPathSafety.RequireSeparate(prepared,target);
        DeploymentPathSafety.RequireSeparate(prepared,backup);
        using var receipt=RecoveryReceiptLease<StoredManifest>.Open(backup+".complete.json");
        var manifest=ReadCompatibleManifest(receipt.Value,project,target);
        Verify(backup,manifest.Inventory);
        CopyNewTree(backup,prepared,ct);
        Verify(prepared,manifest.Inventory);
        Verify(backup,manifest.Inventory);
        RequireNotRetiring(backup);
        ct.ThrowIfCancellationRequested();
        return manifest;
    }
}
