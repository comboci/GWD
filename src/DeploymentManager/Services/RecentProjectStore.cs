using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

internal sealed record RecentProject(string Name, string Path, DateTime LastUseUtc, bool Valid, string Detail);
internal sealed class RecentProjectStore(AppDataService data)
{
    internal string ProfilesFolder => Path.Combine(data.Root, "Profiles");
    private string UsesFolder => Path.Combine(data.Root, "ProfileUsage");
    private string UsePath(string path) => Path.Combine(UsesFolder,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()))) + ".json");

    internal IReadOnlyList<RecentProject> List()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { ProfilesFolder, data.Projects })
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var p in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
                    paths.Add(Path.GetFullPath(p));
            }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Project profile inventory"); }
        }
        // External profile paths selected explicitly by the user are also recent.
        if (Directory.Exists(UsesFolder))
        {
            try
            {
                foreach (var p in Directory.EnumerateFiles(UsesFolder, "*.json", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        using var j = JsonDocument.Parse(File.ReadAllText(p));
                        if (j.RootElement.TryGetProperty("path", out var path) && Path.IsPathFullyQualified(path.GetString() ?? ""))
                            paths.Add(Path.GetFullPath(path.GetString()!));
                    }
                    catch (Exception ex) { InternalDiagnostics.Record(ex, "Read recent-project usage"); }
                }
            }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Recent-project usage inventory"); }
        }
        var result = new List<RecentProject>();
        foreach (var p in paths)
        {
            var name = Path.GetFileNameWithoutExtension(p);
            var modified = File.Exists(p) ? File.GetLastWriteTimeUtc(p) : DateTime.MinValue;
            var use = UsePath(p);
            var used = File.Exists(use) ? File.GetLastWriteTimeUtc(use) : modified;
            try
            {
                if (!File.Exists(p)) throw new FileNotFoundException("Profile no longer exists.");
                var loaded = WizardForm.ReadProjectProfileFile(p);
                if (string.IsNullOrWhiteSpace(loaded.Profile.ApplicationName))
                    throw new InvalidDataException("Profile identity is incomplete.");
                result.Add(new(loaded.Profile.ApplicationName,p,used,true,File.Exists(use) ? "Last used" : "Last modified (not yet used)"));
            }
            catch (Exception ex) { result.Add(new(name,p,used,false,SecretRedactor.Redact(ex.Message))); }
        }
        return result.OrderByDescending(x=>x.LastUseUtc).ThenBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal void RecordUse(string path)
    {
        try
        {
            Directory.CreateDirectory(UsesFolder);
            var target=UsePath(path);
            var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,JsonSerializer.Serialize(new{path=Path.GetFullPath(path),usedUtc=DateTime.UtcNow}));
                File.Move(temp,target,overwrite:true);
            }
            finally { if(File.Exists(temp))File.Delete(temp); }
        }
        catch(Exception ex){InternalDiagnostics.Record(ex,"Record recent profile use");}
    }
}
