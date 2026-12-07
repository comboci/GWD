using GenericWeb.DeploymentManager.Models;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private bool _recoveryReleaseVerified;
    private bool _keyringExplicitProfile;
    private string? _effectiveKeyringPath;
    private bool _effectiveKeyringRequiresUserProfile;
    private bool _effectiveSecurityKeyring;
    private string? _effectiveWindowsDefaultKeyring;

    private static bool ExistsRegularFile(string path)
    {
        DeploymentPathSafety.Normalize(path);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Expected a regular protected file: " + path);
        return true;
    }

    private static bool HasIncompletePayload(string root) => ReadIncompletePayloadMarker(root) is not null;

    // Legacy staging/folder-swap markers contain timestamps. Direct transfer
    // writes its attempt ID instead. Neither format alone authorizes recovery.
    private static string? ReadIncompletePayloadMarker(string root)
    {
        var marker = DeploymentPathSafety.Normalize(Path.Combine(root, ".deployment-incomplete"));
        if (!SourceMetadata.OptionalFile(marker)) return null;
        var value = SourceMetadata.ReadText(marker, 128).Trim();
        if (Guid.TryParseExact(value, "N", out var attempt) && attempt != Guid.Empty)
            return value;
        if (value.Length > 0 && DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _))
            return value;
        throw new IOException("Incomplete marker has unknown format. Original files retained: " + marker);
    }

    public static bool MatchesHttpBinding(string bindings, int port, string? host, string? ip = null)
    {
        if (port is < 1 or > 65535) return false;
        host = (host ?? "").Trim();
        foreach (var binding in bindings.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(binding, @"\Ahttp/(?<ip>.+):(?<port>[0-9]+):(?<host>[^:]*)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success && int.TryParse(match.Groups["port"].Value, out var actualPort) &&
                (string.IsNullOrEmpty(ip) || string.Equals(match.Groups["ip"].Value, ip, StringComparison.OrdinalIgnoreCase)) &&
                actualPort == port && string.Equals(match.Groups["host"].Value, host, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsHttpProtocolMismatch(int status, Uri? location, string body)
        => (status is >= 300 and < 400 && location is { IsAbsoluteUri: true } &&
                location.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || (status == 403 && body.Contains("403.4", StringComparison.OrdinalIgnoreCase))
            || (status is >= 400 and < 500 && body.Contains("HTTPS_REQUIRED", StringComparison.OrdinalIgnoreCase));

    private async Task RequireSelectedHttpBindingAsync(DeploymentProfile profile, CancellationToken ct)
    {
        var bindings = await Iis().CheckedAsync($"list site /name:\"{profile.SiteName}\" /text:bindings", ct);
        if (!MatchesHttpBinding(bindings.Output.Trim(), profile.HttpPort, profile.HostHeader, string.IsNullOrEmpty(profile.IisBindingIp) ? null : IisEndpoint.BindingIp(profile)))
            throw new IOException($"HTTP_BINDING_MISMATCH: selected site must own an HTTP binding for port {profile.HttpPort} and selected host. No HTTPS binding, certificate, or other site binding was modified.");
    }

    private async Task RequireExclusivePhysicalTargetAsync(DeploymentProfile profile, CancellationToken ct, bool compareLocalVolumes = false)
    {
        var target = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        var inventory = await Iis().CheckedAsync("list vdir /xml", ct);
        if(inventory.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
            throw new IOException("IIS inventory was truncated; physical target cannot be verified.");
        var vdirs = IisInventoryParser.ParseVirtualDirectories(inventory.Output);
        var rootName = profile.SiteName + "/";
        if (!vdirs.TryGetValue(rootName, out var physical) ||
            !PathsEqual(DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(physical)), target))
            throw new IOException("Recovery target is not the selected IIS root virtual directory.");
        foreach (var (name, path) in vdirs)
        {
            if (string.Equals(name, rootName, StringComparison.OrdinalIgnoreCase)) continue;
            var other = DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(path));
            if (DeploymentPathSafety.Contains(target, other) || DeploymentPathSafety.Contains(other, target))
                throw new IOException("Recovery target overlaps another IIS application or virtual directory: " + name);
            if (compareLocalVolumes)
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(target, other);
        }
    }

    private void ValidatePreparedRecoveryIntegrity(string staging)
    {
        if (!FullSha256Enabled)
        {
            var validation = ValidatePreparedPublish(staging);
            if (!validation.Ok) throw new IOException(validation.Detail);
            return;
        }
        var file = Path.Combine(staging, "gwd-release-integrity.json");
        if (!ExistsRegularFile(file)) throw new IOException("Prepared recovery requires a release integrity manifest.");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        var root = doc.RootElement;
        if(IsServerHostedRelease(root))
        {
            RequireServerHostedIntegrity(staging,root);
            return;
        }
        _ = ReadOperationId(root);
        string Read(string name) => root.TryGetProperty(name, out var value) &&
            value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() ?? "" : "";
        if (!string.Equals(Read("frontendSha256"), HashDirectory(Path.Combine(staging, "wwwroot")), StringComparison.Ordinal) ||
            !string.Equals(Read("apiPayloadSha256"), HashPublishedApiPayload(staging), StringComparison.Ordinal))
            throw new IOException("Prepared recovery artifact integrity could not be established; IIS was not stopped.");
    }

    private static readonly string[] ConventionalPersistentDirectories =
        ["App_Data", "Data", "Uploads", "Attachments", "KeyRing", "Keys", "DataProtection-Keys"];

    private static string[] GetPersistentDirectories(DeploymentProfile profile, string root)
    {
        var paths = (profile.PreserveProductionDirectories ?? []).Concat(ConventionalPersistentDirectories)
            .Concat(ConventionalPersistentDirectories.Select(x => Path.Combine("wwwroot", x)));
        var result = new List<string>();
        foreach (var relative in paths.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = DeploymentPathSafety.RelativeFile(root, relative);
            if (!Directory.Exists(path))
            {
                if (File.Exists(path) && (profile.PreserveProductionDirectories ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase))
                    throw new IOException("Configured persistent directory is a file: " + relative);
                continue;
            }
            // Mutable data cannot be silently inserted into the hashed frontend.
            // Retain original tree and require a verified external storage layout.
            var normalizedRelative = Path.GetRelativePath(root, path);
            if (normalizedRelative.Equals("wwwroot", StringComparison.OrdinalIgnoreCase) ||
                normalizedRelative.StartsWith("wwwroot" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Persistent data overlaps frontend release integrity: " + relative + ". Move data to an application-configured external storage location before replacing this payload.");
            DeploymentPathSafety.RequirePlainTree(path);
            if (result.Any(existing => DeploymentPathSafety.Contains(DeploymentPathSafety.RelativeFile(root, existing), path)))
                continue;
            result.RemoveAll(existing => DeploymentPathSafety.Contains(path, DeploymentPathSafety.RelativeFile(root, existing)));
            result.Add(normalizedRelative);
        }
        return result.ToArray();
    }

    private void PreservePersistentDirectories(DeploymentProfile profile, string previousRoot, string preparedRoot, CancellationToken ct)
    {
        if (!Directory.Exists(previousRoot)) return;
        foreach (var relative in GetPersistentDirectories(profile, previousRoot))
        {
            ct.ThrowIfCancellationRequested();
            var previous = DeploymentPathSafety.RelativeFile(previousRoot, relative);
            var next = DeploymentPathSafety.RelativeFile(preparedRoot, relative);
            var inventory = CaptureRecoveryInventory(previous, ct);
            if (File.Exists(next)) throw new IOException("Persistent directory conflicts with a release file: " + relative);
            CopyDirectory(previous, next, ct);
            // Preserve all old bytes, including any new data written before a
            // failed attempt is rolled back. Extra files in the new tree may
            // remain; the untouched originals and rollback copy are retained.
            var copied = CaptureRecoveryInventory(next, ct);
            if (inventory.Any(pair => !copied.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
                throw new IOException("Persistent data copy failed SHA256 verification: " + relative);
            VerifyRecoveryInventory(previous, inventory, ct);
            _runner.Report("[DATA] Verified preserved directory: " + relative + "; entries=" + inventory.Count);
        }
    }

    // Read both trees: inspecting only the live tree misses stale-only
    // mutable files which must not be reintroduced by a release rollback.
    private static HashSet<string> DiscoverRollbackDataFiles(DeploymentProfile profile, string live, string prepared, CancellationToken ct)
    {
        var detected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // An external database is not part of either app payload. Compare
        // only candidate paths inside the validated live tree.
        var database = string.IsNullOrWhiteSpace(profile.DatabaseFilePath) ? null : profile.DatabaseFilePath;
        foreach (var root in new[] { live, prepared })
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, path);
                if (MinimalPersistentFile(relative) || (database is not null &&
                    PathsEqual(DeploymentPathSafety.RelativeFile(live, relative), database)))
                    detected.Add(relative);
            }
        }
        return detected;
    }

    // Rollback is a release operation, not a historical data restore. The
    // old backup may contain records deleted since its capture. Never merge
    // those old-only entries back into the live application.
    private void PreserveRollbackPersistentData(DeploymentProfile profile,string live,string prepared,CancellationToken ct)
    {
        DeploymentPathSafety.RequireSeparate(live,prepared);
        DeploymentPathSafety.RequirePlainTree(live);
        DeploymentPathSafety.RequirePlainTree(prepared);
        if(!Directory.Exists(live)||!Directory.Exists(prepared))
            throw new IOException("Rollback requires both the current and prepared application trees.");
        var detectedFiles = DiscoverRollbackDataFiles(profile, live, prepared, ct);
        var browserLive=ExistsRegularFile(Path.Combine(live,BrowserReleaseManifest));
        var browserPrior=ExistsRegularFile(Path.Combine(prepared,BrowserReleaseManifest));
        var classicLive=ExistsRegularFile(Path.Combine(live,ClassicReleaseManifest));
        var classicPrior=ExistsRegularFile(Path.Combine(prepared,ClassicReleaseManifest));
        if(browserLive||browserPrior||classicLive||classicPrior)
        {
            if(browserLive!=browserPrior||classicLive!=classicPrior||browserPrior&&classicPrior)
                throw new IOException("Rollback release technology differs; no mutable overlay is authorized.");
            if (detectedFiles.Count != 0 || GetPersistentDirectories(profile,live).Length!=0 ||
                GetPersistentDirectories(profile,prepared).Length!=0)
                throw new IOException("Immutable release contains mutable files or directories; isolated recovery required.");
            if(browserPrior){RequireBrowserProfile(profile);_=ReadBrowserRelease(prepared,ct);}
            else{RequireClassicProfile(profile);_=ReadClassicRelease(prepared,ct);}
            // These contracts already bind their complete file inventory.
            // Do not overlay Core configuration onto them.
            return;
        }
        if (detectedFiles.Any(relative => relative.StartsWith("wwwroot" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("A persistent file overlaps frontend release integrity. Rollback was blocked; review isolated data recovery.");

        var directories=GetPersistentDirectories(profile,live).Concat(GetPersistentDirectories(profile,prepared))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var inventories=new Dictionary<string,Dictionary<string,string>>(StringComparer.OrdinalIgnoreCase);
        foreach(var relative in directories)
        {
            ct.ThrowIfCancellationRequested();
            var current=DeploymentPathSafety.RelativeFile(live,relative);
            var prior=DeploymentPathSafety.RelativeFile(prepared,relative);
            if(!Directory.Exists(current))
                throw new IOException("Rollback would resurrect an absent persistent directory: "+relative);
            var inventory=CaptureRecoveryInventory(current,ct);
            if(Directory.Exists(prior)&&CaptureRecoveryInventory(prior,ct).Keys.Any(key=>!inventory.ContainsKey(key)))
                throw new IOException("Rollback would resurrect historical-only persistent entries: "+relative+". Review an isolated data recovery instead.");
            inventories.Add(relative,inventory);
        }
        var files=new List<(string Source,string Destination,string Hash)>();
        detectedFiles.UnionWith((profile.PreserveProductionFiles ?? []).Where(relative => !string.IsNullOrWhiteSpace(relative)));
        foreach (var relative in detectedFiles)
        {
            var current=DeploymentPathSafety.RelativeFile(live,relative);
            var prior=DeploymentPathSafety.RelativeFile(prepared,relative);
            if(Directory.Exists(current)||Directory.Exists(prior))
                throw new IOException("Preserved production file conflicts with a directory: "+relative);
            if(!ExistsRegularFile(current))
            {
                if(ExistsRegularFile(prior))throw new IOException("Rollback would resurrect an absent production file: "+relative);
                continue;
            }
            files.Add((current,prior,WorkspaceSynchronizer.Hash(current)));
        }
        // All compatibility checks precede any writes to the prepared copy.
        PreservePersistentDirectories(profile,live,prepared,ct);
        foreach(var file in files)
        {
            ct.ThrowIfCancellationRequested();
            using var input=new FileStream(file.Source,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input))!=file.Hash)
                throw new IOException("Production settings changed during rollback preparation.");
            input.Position=0;
            Directory.CreateDirectory(Path.GetDirectoryName(file.Destination)!);
            using(var output=new FileStream(file.Destination,FileMode.Create,FileAccess.Write,FileShare.None))
            { input.CopyTo(output);output.Flush(true); }
            if(WorkspaceSynchronizer.Hash(file.Destination)!=file.Hash)
                throw new IOException("Preserved production file hash mismatch.");
        }
        foreach(var (relative,inventory) in inventories)
        {
            VerifyRecoveryInventory(DeploymentPathSafety.RelativeFile(live,relative),inventory,ct);
            VerifyRecoveryInventory(DeploymentPathSafety.RelativeFile(prepared,relative),inventory,ct);
        }
        foreach(var file in files)
            if(WorkspaceSynchronizer.Hash(file.Source)!=file.Hash||WorkspaceSynchronizer.Hash(file.Destination)!=file.Hash)
                throw new IOException("Production settings changed before rollback swap.");
    }

    public async Task ValidateManualRollbackLocationAsync(DeploymentProfile profile,string backup,string prepared,CancellationToken ct=default)
    {
        RequireOwnedIisTarget(profile,requireMutation:false);
        await RequireExclusivePhysicalTargetAsync(profile,ct);
        backup=DeploymentPathSafety.RequireExclusiveLocalTarget(backup);
        prepared=DeploymentPathSafety.RequireExclusiveLocalTarget(prepared);
        RecoveryPointContract.RequireSeparateFromProject(profile,backup);
        DeploymentPathSafety.RequireSeparate(backup,prepared);
        await RequireRecoveryRootOutsideIisAsync(backup,ct);
        await RequireRecoveryRootOutsideIisAsync(prepared,ct);
        RequirePrivateRecoveryDirectory(backup);
    }

    // CLI uses the same data-preserving preparation as automatic rollback.
    public async Task PrepareManualRollbackDataAsync(DeploymentProfile profile,string prepared,CancellationToken ct=default)
    {
        if(profile.DeploymentLayout!="Single Folder"||profile.UseDefaultIisWebsite)
            throw new IOException("Manual file rollback requires a dedicated Single Folder target.");
        RequireOwnedIisTarget(profile,requireMutation:true);
        await RequireObservedSiteIdentityAsync(profile,ct);
        var states=await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
        if(states.Site!="Stopped"||states.Pool!="Stopped")throw new IOException("Manual rollback preparation requires both IIS objects stopped.");
        await Iis().RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        await RequireExclusivePhysicalTargetAsync(profile,ct);
        if(!PathsEqual(Path.GetDirectoryName(DeploymentPathSafety.Normalize(prepared))!,Path.GetDirectoryName(DeploymentPathSafety.Normalize(profile.HostingRoot))!))
            throw new IOException("Manual rollback prepared copy must be a sibling of the live target.");
        await RequireRecoveryRootOutsideIisAsync(prepared,ct);
        if(HasIncompletePayload(prepared))throw new IOException("Incomplete backup release cannot be activated.");
        var specialized = ExistsRegularFile(Path.Combine(prepared, BrowserReleaseManifest)) ||
            ExistsRegularFile(Path.Combine(prepared, ClassicReleaseManifest));
        var integrity = ExistsRegularFile(Path.Combine(prepared, "gwd-release-integrity.json"));
        var classicConfig = !specialized && !integrity && !ValidatePreparedPublish(prepared).Ok &&
            ExistsRegularFile(Path.Combine(prepared, "web.config"));
        void VerifyPreparedApplication()
        {
            if (specialized) return;
            if (integrity) ValidatePreparedRecoveryIntegrity(prepared);
            else if (!ValidatePreparedPublish(prepared).Ok)
            {
                var classic = classicConfig && Directory.Exists(Path.Combine(prepared, "bin"));
                ValidateTechnologyPayload(classic ? TechnologyBuildStrategy.ClassicMsBuild : TechnologyBuildStrategy.StaticCopy, prepared, ct);
            }
        }
        VerifyPreparedApplication();
        var dataProfile = profile.SnapshotForHealth();
        var currentFiles = new HashSet<string>(profile.PreserveProductionFiles ?? [], StringComparer.OrdinalIgnoreCase);
        if (classicConfig) currentFiles.Add("web.config");
        dataProfile.PreserveProductionFiles = currentFiles.ToArray();
        PreserveRollbackPersistentData(dataProfile,profile.HostingRoot,prepared,ct);
        VerifyPreparedApplication();
        if (ExistsRegularFile(Path.Combine(prepared, ClassicReleaseManifest)) &&
            ReadClassicRelease(prepared, ct).DatabaseBinding != ClassicDatabaseBinding(profile))
            throw new IOException("Classic backup database selection differs from the selected profile.");
        await RequireObservedSiteIdentityAsync(profile,ct);
        await RequireExclusivePhysicalTargetAsync(profile,ct);
        states=await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
        if(states.Site!="Stopped"||states.Pool!="Stopped")throw new IOException("IIS state changed during manual rollback preparation.");
        RequireOwnedIisTarget(profile,requireMutation:true);
    }

    private sealed record KeyringSettings(string? Path, bool RequiresUserProfile,
        bool SecurityContract = false, string? WindowsDefaultRelative = null);

    // Explicit Windows fallback declaration uses the same CommonApplicationData
    // resolution as the consuming application, never the deployment folder.
    internal static string ResolveWindowsKeyringDefault(string commonData, string relative)
    {
        if (string.IsNullOrWhiteSpace(commonData) || !Path.IsPathFullyQualified(commonData))
            throw new IOException("Windows CommonApplicationData is unavailable.");
        var parts = relative.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        if (parts.Length < 2 || parts.Any(x => x.Length == 0 || x is "." or ".." ||
            x.EndsWith('.') || x.EndsWith(' ') || x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || x.Contains(':')))
            throw new IOException("Security:DataProtectionWindowsDefaultPath must be a dedicated relative directory.");
        var root = Path.GetFullPath(commonData);
        var path = Path.GetFullPath(Path.Combine(new[] { root }.Concat(parts).ToArray()));
        if (PathsEqual(root, path) || !DeploymentPathSafety.Contains(root, path))
            throw new IOException("Windows Data Protection default escapes CommonApplicationData.");
        return path;
    }

    private static KeyringSettings ReadKeyringSettings(string root)
    {
        string? path = null;
        bool loadProfile = false;
        string? securityPath = null, windowsDefault = null, certificate = null;
        static string? ReadString(JsonObject section, string key, string? previous)
        {
            if (!section.TryGetPropertyValue(key, out var value)) return previous;
            if (value is null) return null;
            if (value is not JsonValue v || !v.TryGetValue<string>(out var s))
                throw new IOException("Invalid Security Data Protection declaration: " + key);
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        // These are supported configuration contracts, not an inference that
        // every ASP.NET application reads them. Production overrides base.
        foreach (var filename in new[] { "appsettings.json", "appsettings.Production.json" })
        {
            var file = Path.Combine(root, filename);
            if (!ExistsRegularFile(file)) continue;
            DeploymentPathSafety.Normalize(file);
            var json = JsonNode.Parse(File.ReadAllText(file), documentOptions: new System.Text.Json.JsonDocumentOptions
            { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw new IOException("Invalid application settings object: " + filename);
            if (json["Security"] is JsonObject security)
            {
                securityPath = ReadString(security, "DataProtectionKeysPath", securityPath);
                windowsDefault = ReadString(security, "DataProtectionWindowsDefaultPath", windowsDefault);
                certificate = ReadString(security, "DataProtectionCertificateThumbprint", certificate);
            }
            if (json["DataProtection"] is not JsonObject protection) continue;
            var configured = new[] { "KeyRingPath", "KeysPath", "KeyPath", "KeyDirectory", "KeyRingDirectory" }
                .Select(key => protection[key]).OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var text) ? text : null)
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (configured.Length > 1) throw new IOException("Conflicting DataProtection paths in " + filename);
            if (configured.Length == 1) path = configured[0];
            foreach (var key in new[] { "LoadUserProfile", "UseDpapi", "ProtectKeysWithDpapi" })
                if (protection[key] is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled)
                    loadProfile = true;
        }
        var config = Path.Combine(root, "web.config");
        if (ExistsRegularFile(config))
        {
            DeploymentPathSafety.Normalize(config);
            using var reader = XmlReader.Create(config, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var xml = XDocument.Load(reader);
            var paths = xml.Descendants("environmentVariable")
                .Where(element => new[] { "DataProtection__KeyRingPath", "DataProtection__KeysPath", "DataProtection__KeyPath",
                    "DataProtection__KeyDirectory", "DataProtection__KeyRingDirectory" }
                    .Contains((string?)element.Attribute("name"), StringComparer.OrdinalIgnoreCase))
                .Select(element => (string?)element.Attribute("value")).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length > 1 || (paths.Length == 1 && path is not null && !string.Equals(path, paths[0], StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Conflicting DataProtection configuration between JSON and IIS environment variables.");
            if (paths.Length == 1) path = paths[0];
            string? SecurityEnvironment(string name, string? configured)
            {
                var values = xml.Descendants("environmentVariable")
                    .Where(e => string.Equals((string?)e.Attribute("name"), name, StringComparison.OrdinalIgnoreCase))
                    .Select(e => (string?)e.Attribute("value")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (values.Length > 1 || (values.Length == 1 && string.IsNullOrWhiteSpace(values[0])))
                    throw new IOException("Ambiguous IIS Data Protection environment declaration: " + name);
                // Reject conflicts rather than provisioning a different keyring.
                if (values.Length == 1 && configured is not null &&
                    !string.Equals(configured, values[0], StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Conflicting JSON and IIS Data Protection declarations: " + name);
                return values.Length == 1 ? values[0] : configured;
            }
            securityPath = SecurityEnvironment("Security__DataProtectionKeysPath", securityPath);
            windowsDefault = SecurityEnvironment("Security__DataProtectionWindowsDefaultPath", windowsDefault);
            certificate = SecurityEnvironment("Security__DataProtectionCertificateThumbprint", certificate);
        }
        if (securityPath is null && windowsDefault is null) return new(path, loadProfile);
        // An explicitly configured external Security path always wins over the
        // Windows fallback, matching the application. No guessing from a project name.
        var effective = securityPath ?? ResolveWindowsKeyringDefault(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), windowsDefault!);
        if (!Path.IsPathFullyQualified(effective))
            throw new IOException("Security:DataProtectionKeysPath must be absolute in Production.");
        if (path is not null && !PathsEqual(Environment.ExpandEnvironmentVariables(path), effective))
            throw new IOException("Conflicting generic and Security Data Protection keyring paths.");
        return new(effective, loadProfile || string.IsNullOrWhiteSpace(certificate), true,
            securityPath is null ? windowsDefault : null);
    }

    private static string NormalizeKeyringPath(DeploymentProfile profile, string path)
    {
        var keyring = DeploymentPathSafety.RequireApplicationDirectory(Environment.ExpandEnvironmentVariables(path.Trim()));
        // These trees can be replaced, copied, or cleaned; keys must never be in them.
        foreach (var root in new[] { profile.HostingRoot, Path.Combine(profile.DeploymentRoot, "Staging"),
            string.IsNullOrWhiteSpace(profile.BackupRoot) ? null : profile.BackupRoot,
            Path.Combine(profile.DeploymentRoot, "Backups", SanitizeFolderName(profile.ApplicationName)),
            profile.ApplicationBackupRoot, profile.DatabaseBackupRoot, profile.RecoveryBackupRoot,
            profile.SourceFolder, profile.ReadyPublishFolder, profile.WorkspaceRoot }.Where(x => !string.IsNullOrWhiteSpace(x)))
            DeploymentPathSafety.RequireSeparate(root!, keyring);
        return keyring;
    }

    private void ValidatePersistentKeyring(DeploymentProfile profile, string oldRoot, string staging)
    {
        _keyringExplicitProfile = !string.IsNullOrWhiteSpace(profile.DataProtectionKeyRingPath);
        var previous = ReadKeyringSettings(oldRoot);
        var next = ReadKeyringSettings(staging);
        var configured = new[] { profile.DataProtectionKeyRingPath, previous.Path, next.Path }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => NormalizeKeyringPath(profile, x!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (configured.Length > 1)
            throw new IOException("DataProtection keyring path changed or conflicts with the previous release. Existing keys were not moved or replaced.");
        _effectiveKeyringPath = configured.Length == 0 ? null : configured[0];
        _effectiveKeyringRequiresUserProfile = profile.DataProtectionRequiresUserProfile ||
            previous.RequiresUserProfile || next.RequiresUserProfile;
        _effectiveSecurityKeyring = previous.SecurityContract || next.SecurityContract;
        _effectiveWindowsDefaultKeyring = next.WindowsDefaultRelative ?? previous.WindowsDefaultRelative;
        // A preserved explicit path must never be replaced by a newly introduced fallback.
        if (previous.SecurityContract && previous.WindowsDefaultRelative is null)
            _effectiveWindowsDefaultKeyring = null;
    }

    private void PreparePersistentKeyringConfiguration(DeploymentProfile profile, string prepared)
    {
        if (string.IsNullOrWhiteSpace(_effectiveKeyringPath)) return;
        var path = NormalizeKeyringPath(profile, _effectiveKeyringPath);
        var configured = ReadKeyringSettings(prepared).Path;
        if (configured is not null)
        {
            if (!PathsEqual(NormalizeKeyringPath(profile, configured), path))
                throw new IOException("Prepared payload would switch the existing keyring.");
            return;
        }
        if (!_keyringExplicitProfile && _effectiveWindowsDefaultKeyring is null)
            throw new IOException("The previously configured keyring setting disappeared from the new payload. Existing keys were retained; application configuration consumption must be established.");
        if (_effectiveSecurityKeyring && _effectiveWindowsDefaultKeyring is null)
            throw new IOException("An explicit Security keyring path disappeared; retain the application's exact Security declaration.");
        // A preserved legacy Production file can lack the newly declared
        // Windows fallback. Add only that declaration; never change its SQL or
        // other settings, or substitute the generic keyring contract.
        // Explicit profile declaration selects the generic JSON contract.
        // Applications must actually consume DataProtection:KeyRingPath.
        var settings = Path.Combine(prepared, "appsettings.Production.json");
        var node = File.Exists(settings)
            ? JsonNode.Parse(File.ReadAllText(settings), documentOptions: new System.Text.Json.JsonDocumentOptions
                { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
            : new JsonObject();
        if (node is null) throw new IOException("Invalid Production configuration for DataProtection.");
        if (_effectiveWindowsDefaultKeyring is { } relative)
        {
            if (!PathsEqual(path, ResolveWindowsKeyringDefault(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), relative)))
                throw new IOException("Preserved production settings conflict with the declared Windows keyring.");
            if (node["Security"] is null) node["Security"] = new JsonObject();
            if (node["Security"] is not JsonObject security) throw new IOException("Invalid Security configuration object.");
            security["DataProtectionWindowsDefaultPath"] = relative;
        }
        else
        {
            if (node["DataProtection"] is null) node["DataProtection"] = new JsonObject();
            if (node["DataProtection"] is not JsonObject section) throw new IOException("Invalid DataProtection configuration object.");
            section["KeyRingPath"] = path;
        }
        var temporary = settings + ".gwd-keyring-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, node.ToJsonString(new() { WriteIndented = true }));
            var hash = _canUndoMinimal ? WorkspaceSynchronizer.Hash(temporary) : null;
            File.Move(temporary, settings, overwrite: true);
            RecordMinimalWrite(settings, hash);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void RequirePrivateKeyAcl(FileSystemSecurity acl, SecurityIdentifier pool)
    {
        var broad = new[] { new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null),
            new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
            new SecurityIdentifier("S-1-5-32-568") };
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.IdentityReference is not SecurityIdentifier sid) continue;
            if (rule.AccessControlType == AccessControlType.Allow &&
                (broad.Contains(sid) || (sid.Value.StartsWith("S-1-5-82-", StringComparison.Ordinal) && !sid.Equals(pool))))
                throw new IOException("Keyring has a broad public/group access rule; existing keys and ACL retained.");
            if (rule.AccessControlType == AccessControlType.Deny && sid.Equals(pool) &&
                (rule.FileSystemRights & FileSystemRights.Modify) != 0)
                throw new IOException("Keyring denies its configured IIS identity; existing ACL retained.");
        }
    }

    private static void RequirePoolModify(FileSystemSecurity acl, SecurityIdentifier pool)
    {
        RequirePrivateKeyAcl(acl, pool);
        FileSystemRights allowed = 0;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.IdentityReference.Equals(pool) && rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0)
                allowed |= rule.FileSystemRights;
        if ((allowed & FileSystemRights.Modify) != FileSystemRights.Modify)
            throw new IOException("Required keyring AppPool Modify ACL could not be verified.");
    }

    private async Task<SecurityIdentifier> ResolvePoolSidAsync(DeploymentProfile profile, CancellationToken ct)
    {
        var iis = Iis();
        await iis.RequireExclusivePoolAsync(profile.SiteName, profile.AppPoolName, ct);
        var query = $"list apppool /name:\"{profile.AppPoolName}\" /text:processModel.";
        var identity = (await iis.CheckedAsync(query + "identityType", ct)).Output.Trim();
        switch (identity)
        {
            case "0": case "LocalSystem": return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            case "1": case "LocalService": return new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            case "2": case "NetworkService": return new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            case "3": case "SpecificUser":
                var user = (await iis.CheckedAsync(query + "userName", ct)).Output.Trim();
                if (user.StartsWith(@".\", StringComparison.Ordinal)) user = Environment.MachineName + user[1..];
                if (string.IsNullOrWhiteSpace(user)) throw new IOException("IIS pool account is unavailable.");
                return (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));
            case "4": case "ApplicationPoolIdentity":
                return (SecurityIdentifier)new NTAccount("IIS AppPool", profile.AppPoolName).Translate(typeof(SecurityIdentifier));
            default: throw new IOException("Unsupported IIS pool identity: " + identity);
        }
    }

    private async Task GrantPersistentDataAccessAsync(DeploymentProfile profile, CancellationToken ct)
    {
        var data = DeploymentPathSafety.RequireExclusiveLocalTarget(ProjectStorage.Data(profile));
        await RequireRecoveryRootOutsideIisAsync(data, ct);
        var sid = await ResolvePoolSidAsync(profile, ct);
        Directory.CreateDirectory(data);
        DeploymentPathSafety.Normalize(data);
        await _runner.RunCheckedAsync("icacls.exe", $"\"{data}\" /grant \"*{sid.Value}:(OI)(CI)M\"", ct: ct);
    }

    private bool PreserveExistingIisConfiguration(DeploymentProfile profile) =>
        profile.TargetMode == "Local Server" && profile.DeploymentLayout == "Single Folder" &&
        profile.IisSiteSelection is ("Existing" or "By name") && _authorizedInitialTarget is null;

    // Existing IIS configuration is owned by the independent utility. Detect a
    // missing keyring-related pool setting before STOP or hosted-file mutation.
    private async Task RequireExistingKeyringPoolProfileAsync(DeploymentProfile profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_effectiveKeyringPath) || !_effectiveKeyringRequiresUserProfile) return;
        var current = await Iis().CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\" /text:processModel.loadUserProfile", ct);
        if (!current.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            // The explicit Security declaration is a deployment contract for
            // this dedicated pool; only this scoped setting may be provisioned.
            if (!_effectiveSecurityKeyring)
                throw new IOException("Existing IIS pool requires Load User Profile for DataProtection. Configure the pool explicitly before deployment; hosted files were not changed.");
            var sid = await ResolvePoolSidAsync(profile, ct);
            if (!sid.Value.StartsWith("S-1-5-82-", StringComparison.Ordinal))
                throw new IOException("Automatic Data Protection profile setup requires the dedicated ApplicationPoolIdentity.");
            _runner.Report("[KEYRING] The declared DPAPI contract requires Load User Profile; it will be set only after verified STOP.");
        }
    }

    private async Task ProvisionPersistentKeyringAsync(DeploymentProfile profile, string publishFolder, CancellationToken ct,
        bool preservePoolConfiguration = false)
    {
        var settings = ReadKeyringSettings(publishFolder);
        var configured = _effectiveKeyringPath ?? profile.DataProtectionKeyRingPath;
        if (string.IsNullOrWhiteSpace(configured) && string.IsNullOrWhiteSpace(settings.Path)) return;
        var path = NormalizeKeyringPath(profile, string.IsNullOrWhiteSpace(configured) ? settings.Path! : configured);
        if (settings.Path is not null && !PathsEqual(path, NormalizeKeyringPath(profile, settings.Path)))
            throw new IOException("Active configuration does not match the retained keyring.");
        RequireOwnedIisTarget(profile, requireMutation: true);
        await RequireObservedSiteIdentityAsync(profile, ct);
        await RequireRecoveryRootOutsideIisAsync(path, ct);
        await WaitForAppPoolStoppedAsync(profile, ct);
        var iis = Iis();
        var pool = await ResolvePoolSidAsync(profile, ct);
        if (settings.SecurityContract && !pool.Value.StartsWith("S-1-5-82-", StringComparison.Ordinal))
            throw new IOException("The declared Security keyring requires a dedicated ApplicationPoolIdentity for automatic provisioning.");
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var directory = new DirectoryInfo(path);
        bool exists;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Configured keyring is not a plain directory.");
            exists = true;
        }
        catch (FileNotFoundException) { exists = false; }
        catch (DirectoryNotFoundException) { exists = false; }
        DirectorySecurity PrivateAcl()
        {
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.Modify, inheritance, PropagationFlags.None, AccessControlType.Allow));
            return acl;
        }
        if (!exists)
        {
            ct.ThrowIfCancellationRequested();
            directory.Create(PrivateAcl());
        }
        else if (settings.SecurityContract && settings.WindowsDefaultRelative is { } relative &&
            IsDedicatedDefaultKeyring(profile.ApplicationName, relative))
        {
            // The failed startup may have left an empty directory inheriting
            // ProgramData permissions. Repair ONLY the explicit project-specific
            // empty default; never rewrite ACLs on a populated or foreign ring.
            var existing = directory.GetAccessControl(AccessControlSections.Access);
            try { RequirePrivateKeyAcl(existing, pool); }
            catch (IOException) when (!directory.EnumerateFileSystemInfos().Any())
            {
                ct.ThrowIfCancellationRequested();
                DeploymentPathSafety.RequirePlainTree(path);
                await RequireObservedSiteIdentityAsync(profile, ct);
                await WaitForAppPoolStoppedAsync(profile, ct);
                if (directory.EnumerateFileSystemInfos().Any())
                    throw new IOException("Keyring became populated; existing keys and ACL retained.");
                directory.SetAccessControl(PrivateAcl());
                RequirePoolModify(directory.GetAccessControl(AccessControlSections.Access), pool);
                _runner.Report("[KEYRING] Repaired empty declared project keyring with private dedicated-pool ACL; no keys removed.");
            }
        }
        DeploymentPathSafety.RequirePlainTree(path);
        var allDirectories = new[] { directory }.Concat(directory.EnumerateDirectories("*", SearchOption.AllDirectories)).ToArray();
        var allFiles = directory.EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
        // Inspect every ACL before applying changes; never remove existing access
        // rules or overwrite key files, and never grant Everyone/Users.
        foreach (var item in allDirectories) RequirePrivateKeyAcl(item.GetAccessControl(AccessControlSections.Access), pool);
        foreach (var item in allFiles) RequirePrivateKeyAcl(item.GetAccessControl(AccessControlSections.Access), pool);
        foreach (var item in allDirectories)
        {
            ct.ThrowIfCancellationRequested();
            var acl = item.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.Modify, inheritance, PropagationFlags.None, AccessControlType.Allow));
            item.SetAccessControl(acl);
            RequirePoolModify(item.GetAccessControl(AccessControlSections.Access), pool);
        }
        foreach (var item in allFiles)
        {
            ct.ThrowIfCancellationRequested();
            var acl = item.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.Modify, AccessControlType.Allow));
            item.SetAccessControl(acl);
            RequirePoolModify(item.GetAccessControl(AccessControlSections.Access), pool);
        }
        if (_effectiveKeyringRequiresUserProfile || profile.DataProtectionRequiresUserProfile || settings.RequiresUserProfile)
        {
            var current = await iis.CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\" /text:processModel.loadUserProfile", ct);
            if (!current.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                if (preservePoolConfiguration && !settings.SecurityContract)
                    throw new IOException("Existing IIS pool setting changed or is incomplete; no automatic pool reconfiguration is permitted.");
                await RequireObservedSiteIdentityAsync(profile, ct);
                await iis.RequireExclusivePoolAsync(profile.SiteName, profile.AppPoolName, ct);
                await WaitForAppPoolStoppedAsync(profile, ct);
                await iis.CheckedAsync($"set apppool /apppool.name:\"{profile.AppPoolName}\" /processModel.loadUserProfile:true", ct);
                var actual = await iis.CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\" /text:processModel.loadUserProfile", ct);
                if (!actual.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Load User Profile could not be verified for DataProtection.");
            }
        }
        _runner.Report("[KEYRING] External path and private AppPool ACL provisioned; existing key files and pool identity retained. Application configuration consumption must be verified.");
    }

    internal static bool IsDedicatedDefaultKeyring(string application, string relative)
    {
        var parts = relative.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        static string Identity(string s) => new string(s.Where(char.IsAsciiLetterOrDigit).ToArray());
        var name = Identity(application);
        return parts.Length == 2 && name.Length > 0 &&
            string.Equals(name, parts[0], StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parts[1], "DataProtectionKeys", StringComparison.OrdinalIgnoreCase);
    }
}
