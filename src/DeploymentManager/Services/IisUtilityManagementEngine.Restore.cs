using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

internal sealed partial class IisUtilityManagementEngine
{
    // AppCmd backups contain server-wide configuration, not website payloads,
    // database files, private keys or HTTP.sys certificate mappings. Limit
    // automatic restore to the reviewed modern, local HTTP-only contract.
    private static readonly string[] RestoreFileNames =
        ["applicationHost.config", "administration.config", "redirection.config"];
    internal sealed record RestorePreview(string Name, string CandidateSignature, string LiveSignature,
        string Description, SiteTarget[] Sites, string[] Pools, int[] Ports);

    private static string BackupDirectory(string name)
    {
        // Native IIS backups may have user-assigned names containing spaces
        // or Unicode letters. Only a literal quoted leaf name is accepted.
        if (!Regex.IsMatch(name, @"\A[\p{L}\p{N}_][\p{L}\p{N}_. -]{0,127}\z", RegexOptions.CultureInvariant) ||
            name.EndsWith('.') || name.EndsWith(' '))
            throw new IOException("Only literal local AppCmd backup names are supported.");
        var path = DeploymentPathSafety.Normalize(Path.Combine(BackupRoot, name));
        if (!string.Equals(Path.GetDirectoryName(path), DeploymentPathSafety.Normalize(BackupRoot), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Backup path escaped the local IIS backup directory.");
        return path;
    }

    private static (Dictionary<string, string> Files, string[] Unsupported) ReadBackupScope(string name)
    {
        var path = BackupDirectory(name);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unsupported = new List<string>();
        var entries = Directory.EnumerateFileSystemEntries(path).Take(65).ToArray();
        if (entries.Length > 64) throw new IOException("Unexpectedly large native backup directory.");
        foreach (var entry in entries)
        {
            var file = Path.GetFileName(entry);
            if (!RestoreFileNames.Contains(file, StringComparer.OrdinalIgnoreCase) || Directory.Exists(entry))
            {
                unsupported.Add(file);
                continue;
            }
            files.Add(file, HashFile(entry));
        }
        if (!files.ContainsKey("applicationHost.config"))
            throw new IOException("Backup lacks applicationHost.config.");
        return (files, unsupported.ToArray());
    }

    private static Dictionary<string, string> BackupFiles(string name)
    {
        var (files, unsupported) = ReadBackupScope(name);
        if (unsupported.Length != 0)
            throw new IOException("Backup contains unsupported native configuration entries; use IIS Manager for manual restore: " +
                SecretRedactor.Redact(string.Join(", ", unsupported)));
        return files;
    }

    private static string Signature(Dictionary<string, string> files) =>
        string.Join("|", files.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => x.Key.ToUpperInvariant() + ":" + x.Value));

    private static Dictionary<string, string> ReadSupportedLiveFiles()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in RestoreFileNames)
        {
            var path = Path.Combine(IisRoot, "config", name);
            try { files.Add(name, HashFile(path)); }
            catch (FileNotFoundException) when (name != "applicationHost.config" && name != "redirection.config") { }
        }
        return files;
    }

    private static XDocument LoadConfiguration(string path)
    {
        using var stream = new MemoryStream(ReadConfig(path), writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024 });
        return XDocument.Load(reader);
    }

    private static (SiteTarget[] Sites, string[] Pools, int[] Ports, string Summary) ReadRestoreTopology(string path)
    {
        var root = LoadConfiguration(path).Root;
        if (root is null || root.Name != "configuration" ||
            root.DescendantsAndSelf().Any(x => x.Attributes().Any(a =>
                a.Name.LocalName.Equals("configSource", StringComparison.OrdinalIgnoreCase) ||
                a.Name.LocalName.Equals("file", StringComparison.OrdinalIgnoreCase))))
            throw new IOException("Configuration is external or unsupported for automatic restore.");
        var host = root.Elements("system.applicationHost").SingleOrDefault()
            ?? throw new IOException("Missing IIS configuration collection.");
        if (root.Descendants("location").Any(l => l.Descendants("system.applicationHost").Any()))
            throw new IOException("IIS location overrides require manual restore.");
        var sites = host.Elements("sites").SingleOrDefault() ?? throw new IOException("Missing sites.");
        var pools = host.Elements("applicationPools").SingleOrDefault() ?? throw new IOException("Missing pools.");
        if (sites.Elements().Any(x => x.Name.LocalName is not ("site" or "siteDefaults" or "applicationDefaults" or "virtualDirectoryDefaults")) ||
            pools.Elements().Any(x => x.Name.LocalName is not ("add" or "applicationPoolDefaults")))
            throw new IOException("Unsupported inherited IIS site or pool collection.");
        if (sites.Descendants("binding").Any(x => x.Parent?.Name != "bindings" || x.Parent.Parent?.Name != "site" || x.Parent.Parent.Parent != sites))
            throw new IOException("Inherited or nonliteral binding definitions require manual restore.");
        var poolNames = pools.Elements("add").Select(x => (string?)x.Attribute("name") ?? "").ToArray();
        if (poolNames.Any(string.IsNullOrWhiteSpace) || poolNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != poolNames.Length)
            throw new IOException("Pool identities are incomplete or ambiguous.");
        var result = new List<SiteTarget>();
        var portSet = new HashSet<int>();
        var summary = new StringBuilder();
        foreach (var site in sites.Elements("site"))
        {
            var name = (string?)site.Attribute("name") ?? "";
            if (string.IsNullOrWhiteSpace(name) || !long.TryParse((string?)site.Attribute("id"), out var id) || id <= 0)
                throw new IOException("Site identity is incomplete.");
            result.Add(new(name, id));
            summary.AppendLine($"Site {name} (ID {id})");
            if (site.Elements("bindings").Count() > 1 || site.Elements("bindings").Elements().Any(x => x.Name != "binding"))
                throw new IOException("Nonliteral IIS binding collection requires manual restore.");
            foreach (var binding in site.Elements("bindings").Elements("binding"))
            {
                if ((string?)binding.Attribute("protocol") != "http")
                    throw new IOException("Restore of HTTPS, FTP or other non-HTTP bindings is not qualified. AppCmd does not restore HTTP.sys certificates.");
                var information = (string?)binding.Attribute("bindingInformation") ?? "";
                var parsed = IisPortSafety.ParseBindingRows(new[] { (name, "Unknown", "http/" + information) });
                if (parsed.Length != 1) throw new IOException("Unrecognized HTTP binding in restore candidate.");
                portSet.Add(parsed[0].Port);
                summary.AppendLine("  HTTP " + information);
            }
            foreach (var directory in site.Elements("application").Elements("virtualDirectory"))
            {
                var physical = Environment.ExpandEnvironmentVariables((string?)directory.Attribute("physicalPath") ?? "");
                DeploymentPathSafety.RequireExclusiveLocalTarget(physical);
                summary.AppendLine("  Path: " + physical + (Directory.Exists(physical) ? "" : " (missing; content will NOT be restored)"));
            }
        }
        if (result.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count ||
            result.Select(x => x.Id).Distinct().Count() != result.Count)
            throw new IOException("Duplicate site identities in restore candidate.");
        summary.AppendLine("Pools: " + string.Join(", ", poolNames));
        return (result.ToArray(), poolNames, portSet.Order().ToArray(), summary.ToString());
    }

    internal RestorePreview PreviewRestore(Snapshot approved, Backup selection)
    {
        RequireCurrent(approved);
        var files = BackupFiles(selection.Name);
        if (!files.TryGetValue("applicationHost.config", out var fingerprint) || fingerprint != selection.Fingerprint)
            throw new IOException("Backup changed since Scan. Refresh and review.");
        if (files.TryGetValue("redirection.config", out var redirection) && redirection != approved.RedirectionHash)
            throw new IOException("Backup redirection settings differ from this server. Shared or different configuration is not restored.");
        var liveFiles = ReadSupportedLiveFiles();
        if (files.Keys.Any(name => !liveFiles.ContainsKey(name)))
            throw new IOException("A candidate configuration file has no current local counterpart. Manual restore is required.");
        if (liveFiles["applicationHost.config"] != approved.Inventory.Fingerprint)
            throw new IOException("Current configuration changed.");
        // Both directions must be HTTP-only: restoring over a TLS-enabled
        // server could detach HTTP.sys mappings not contained in the backup.
        var current = ReadRestoreTopology(Config);
        var target = ReadRestoreTopology(Path.Combine(BackupDirectory(selection.Name), "applicationHost.config"));
        RequireCurrent(approved);
        if (Signature(files) != Signature(BackupFiles(selection.Name)) ||
            Signature(liveFiles) != Signature(ReadSupportedLiveFiles()))
            throw new IOException("Restore inventory changed during inspection.");
        var description = $"LOCAL SERVER: {Environment.MachineName}\r\nBackup: {selection.Name}\r\n" +
            "This replaces server-wide IIS configuration, temporarily stops IIS, and may autostart sites using restored settings.\r\n" +
            "Website files, certificates, databases and HTTP.sys configuration are NOT restored.\r\n\r\n" +
            "Files to restore: " + string.Join(", ", files.Keys) +
            "\r\nExisting supported configuration files not included in the candidate must remain unchanged: " +
            string.Join(", ", liveFiles.Keys.Except(files.Keys, StringComparer.OrdinalIgnoreCase)) +
            "\r\n\r\nCURRENT SITES / POOLS\r\n" + current.Summary +
            "\r\nRESTORED SITES / POOLS\r\n" + target.Summary;
        return new(selection.Name, Signature(files), Signature(liveFiles), description, target.Sites, target.Pools, target.Ports);
    }

    internal async Task<string> RestoreAsync(Snapshot approved, Backup selection, RestorePreview preview, CancellationToken ct)
    {
        var leases = AcquireTargetLocks(approved, new Change("restore", Sites: preview.Sites, Pools: preview.Pools));
        try
        {
            void RequireApproved()
            {
                var current = PreviewRestore(approved, selection);
                if (current.Name != preview.Name || current.CandidateSignature != preview.CandidateSignature ||
                    current.LiveSignature != preview.LiveSignature)
                    throw new IOException("Restore plan changed after confirmation. No restore authorized.");
            }
            RequireApproved();
            var files = BackupFiles(selection.Name);
            var liveFiles = ReadSupportedLiveFiles();
            if (Signature(files) != preview.CandidateSignature || Signature(liveFiles) != preview.LiveSignature)
                throw new IOException("Restore scope changed after review.");
            var expected = new Dictionary<string, string>(liveFiles, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files) expected[file.Key] = file.Value;
            var expectedSignature = Signature(expected);
            var priorSsl = await ReadSslRawAsync(ct);
            var safety = await CreateBackupAsync(approved, ct);
            try
            {
                var safetyFiles = BackupFiles(safety);
                // A newer safety backup may include additional supported files.
                // All candidate files must have verified recovery copies;
                // every additional included file must also match live bytes.
                if (files.Keys.Any(name => !safetyFiles.ContainsKey(name)) ||
                    safetyFiles.Any(file => !liveFiles.TryGetValue(file.Key, out var hash) || hash != file.Value))
                    throw new IOException("The safety backup does not cover the complete reviewed restore scope.");
            }
            catch (Exception ex)
            {
                throw new IOException("No restore performed. Safety backup retained: " + safety + ". " +
                    SecretRedactor.Redact(ex.Message), ex);
            }
            IisCleanupServiceLease serviceLease;
            try
            {
                RequireApproved();
                ct.ThrowIfCancellationRequested();
                serviceLease = new IisCleanupServiceLease();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException("Native restore was not attempted. Safety backup retained: " +
                    safety + ". " + SecretRedactor.Redact(ex.Message), ex);
            }
            using var services = serviceLease;
            Exception? failure = null;
            var nativeRestoreAttempted = false;
            try
            {
                await services.QuiesceAsync(ct);
                RequireApproved();
                services.EnsureStopped();
                if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => preview.Ports.Contains(x.Port)))
                    throw new IOException("A restored HTTP port is still occupied while IIS is stopped.");
                if (await ReadSslRawAsync(ct) != priorSsl)
                    throw new IOException("HTTP.sys certificate configuration changed. No restore authorized.");
                RequireApproved();
                services.EnsureStopped();
                ct.ThrowIfCancellationRequested();
                // We own the service lease; do not let AppCmd stop/start other
                // services or force dependent service shutdown.
                nativeRestoreAttempted = true;
                var result = await runner.RunAsync(Path.Combine(IisRoot, "appcmd.exe"),
                    "restore backup \"" + selection.Name + "\" /stop:false",
                    ct: CancellationToken.None, timeout: TimeSpan.FromMinutes(2));
                if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
                    result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
                    throw new IOException("Native IIS restore failed or is uncertain (exit " + result.ExitCode + "): " + SecretRedactor.Redact(result.Error + " " + result.Output));
                services.EnsureStopped();
                if (Signature(ReadSupportedLiveFiles()) != expectedSignature)
                    throw new IOException("Restored or untouched configuration bytes do not match the approved plan.");
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try { await services.RestoreAsync(); }
                catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
            }
            if (failure is not null)
                throw new IOException((nativeRestoreAttempted
                    ? "Restore did not verify; configuration may have changed."
                    : "Native restore was not attempted; inspect the IIS service-state result.") +
                    " No automatic retry or rollback. Safety backup: " + safety + ". " + SecretRedactor.Redact(failure.Message), failure);
            try
            {
                var final = await CaptureAsync(CancellationToken.None);
                if (final.Inventory.Fingerprint != selection.Fingerprint || final.RedirectionHash != approved.RedirectionHash ||
                    Signature(ReadSupportedLiveFiles()) != expectedSignature ||
                    await ReadSslRawAsync(CancellationToken.None) != priorSsl ||
                    !final.Inventory.Sites.Select(s => (s.Name, s.Id)).ToHashSet().SetEquals(preview.Sites.Select(s => (s.Name, s.Id))) ||
                    !final.Inventory.Pools.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(preview.Pools))
                    throw new IOException("Configuration or IIS topology does not match the approved restore.");
            }
            catch (Exception ex)
            {
                throw new IOException("Restore postcondition could not be verified. Review live IIS and safety backup: " +
                    safety + ". " + SecretRedactor.Redact(ex.Message), ex);
            }
            ReportVerifiedOperation("[IIS UTILITY] Configuration restore verified: " + selection.Name + "; safety backup: " + safety);
            return safety;
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }
}
