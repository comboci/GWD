using System.Security.Cryptography;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

// Completion sidecars are outside the payload and are never inferred from folder age.
public static class BackupIntegrity
{
    public sealed record Manifest(string Id, string Project, string Target, Dictionary<string, string> Inventory);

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
    public static void CopyNewTree(string source,string destination,CancellationToken ct=default)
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
        var marker = DeploymentPathSafety.Normalize(backup + ".complete.json");
        var temporary = DeploymentPathSafety.Normalize(marker + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Manifest(Guid.NewGuid().ToString("N"), project, DeploymentPathSafety.RequireApplicationDirectory(target), inventory));
                stream.Flush(flushToDisk: true);
            }
            // Publish the completion marker only after its content has been flushed.
            File.Move(temporary, marker);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static Manifest Require(string backup, string project, string target)
    {
        DeploymentPathSafety.RequireSeparate(backup, target);
        DeploymentPathSafety.Normalize(backup + ".complete.json");
        using var receipt=RecoveryReceiptLease<Manifest>.Open(backup+".complete.json");
        var manifest=receipt.Value;
        if (!Guid.TryParseExact(manifest.Id, "N", out _) || manifest.Inventory is null
            || !string.Equals(manifest.Project, project, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(DeploymentPathSafety.RequireApplicationDirectory(manifest.Target), DeploymentPathSafety.RequireApplicationDirectory(target), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Backup ownership/completion metadata does not match the selected project and target.");
        Verify(backup, manifest.Inventory);
        return manifest;
    }
}
