using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// One explicitly installed, local, static portal. No credentials, source paths,
// physical website paths, configuration files or database data enter its catalog.
internal sealed class WebsitePortalService(CommandRunner runner, string appRoot)
{
    internal const string SiteName = "GWD Website Portal";
    internal const string PoolName = "GWDWebsitePortalPool";
    internal const int Port = 80;
    internal const string Address = "http://localhost/";
    internal static string ContentRoot => Path.Combine(
        Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!, "GWDWebsitePortal");
    private static string PrivateRoot(string appRoot) => Path.Combine(appRoot, "WebsitePortal");
    private static string OwnerPath(string appRoot) => Path.Combine(PrivateRoot(appRoot), "owner.json");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IisUtilityManagementEngine _management = new(runner, appRoot);
    private readonly EnvironmentService _environment = new(runner);

    internal sealed record Owner(string Token, long SiteId, bool Enabled)
    {
        // V418 receipts have no pending identity. Never adopt a live IIS site
        // from such a receipt with SiteId=0. New transactions durably record
        // the intended site ID before the native configuration commit.
        public long PendingSiteId { get; init; }
        public string? PendingTopology { get; init; }
        public string? PendingBackup { get; init; }
    }
    internal sealed record Move(IisUtilityManagementEngine.BindingTarget Original, string Ip, int Port,
        string Host, string State);
    internal sealed record Plan(IisLiveInventory.Observation Observation, Owner? Existing, Owner? ReusableContent,
        Move? Relocation, string Description, IisUtilityManagementEngine.PortalRecoveryReview Recovery,
        bool EmptyPrivateState = false);
    internal sealed record StartResult(string Detail, IisUtilityManagementEngine.Change? MovedBinding);
    private sealed record PublicBinding(string Scheme, string Ip, int Port, string Host);
    private sealed record PublicSite(string Name, string State, PublicBinding[] Bindings);
    private sealed record Catalog(int Schema, string PortalId, DateTimeOffset ObservedUtc, bool Logo,
        string LogoVersion, PublicSite[] Sites);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string BindingText(string ip, int port, string host) =>
        ip + ":" + port.ToString(CultureInfo.InvariantCulture) + ":" + host;

    private static FileStream OpenWriter(string appRoot)
    {
        var path = DeploymentPathSafety.Normalize(Path.Combine(PrivateRoot(appRoot), "writer.lock"));
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool ExistsPlain(string path, bool directory)
    {
        DeploymentPathSafety.Normalize(path);
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0 ||
                ((attrs & FileAttributes.Directory) != 0) != directory)
                throw new IOException("Unexpected portal filesystem object: " + path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Owner? ReadOwner(string appRoot)
    {
        var path = OwnerPath(appRoot);
        if (!ExistsPlain(path, directory: false)) return null;
        RequirePortalAcl(PrivateRoot(appRoot), webReadable: false);
        RequirePrivateEntries(appRoot);
        if (new FileInfo(path).Length is <= 0 or > 4096) throw new IOException("Portal ownership receipt is invalid.");
        var owner = JsonSerializer.Deserialize<Owner>(File.ReadAllText(path), JsonOptions)
            ?? throw new IOException("Portal ownership receipt is unreadable.");
        if (!Guid.TryParseExact(owner.Token, "N", out _) || owner.SiteId < 0 || owner.PendingSiteId < 0 ||
            (owner.SiteId == 0 && owner.Enabled) ||
            (owner.SiteId > 0 && owner.PendingSiteId != 0) ||
            (owner.PendingSiteId == 0 && (owner.PendingTopology is not null || owner.PendingBackup is not null)) ||
            (owner.PendingSiteId > 0 && (owner.SiteId != 0 || string.IsNullOrWhiteSpace(owner.PendingBackup))) ||
            (owner.PendingTopology is not null && !PortalRecoveryIsolation.ValidKey(owner.PendingTopology)))
            throw new IOException("Portal ownership receipt is invalid.");
        return owner;
    }

    private static void SecureNewDirectory(string path, bool webReadable)
    {
        if (ExistsPlain(path, directory: true)) throw new IOException("Refusing to adopt an existing unowned portal directory: " + path);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        void Allow(string sid, FileSystemRights rights) => acl.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(sid), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        Allow("S-1-5-18", FileSystemRights.FullControl); // SYSTEM
        Allow("S-1-5-32-544", FileSystemRights.FullControl); // Administrators
        if (webReadable) Allow("S-1-5-32-568", FileSystemRights.ReadAndExecute); // IIS_IUSRS
        new DirectoryInfo(path).Create(acl);
        DeploymentPathSafety.Normalize(path);
        RequirePortalAcl(path, webReadable);
    }

    private static void RequirePortalAcl(string path, bool webReadable)
    {
        if (!ExistsPlain(path, true)) throw new IOException("Portal directory is missing: " + path);
        var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        if (!acl.AreAccessRulesProtected) throw new IOException("Portal ACL is not independently protected: " + path);
        var expected = new Dictionary<string, FileSystemRights>(StringComparer.Ordinal)
        {
            ["S-1-5-18"] = FileSystemRights.FullControl,
            ["S-1-5-32-544"] = FileSystemRights.FullControl
        };
        if (webReadable) expected["S-1-5-32-568"] = FileSystemRights.ReadAndExecute;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            var sid = rule.IdentityReference.Value;
            if (!expected.TryGetValue(sid, out var rights) || !seen.Add(sid) || rule.IsInherited ||
                rule.AccessControlType != AccessControlType.Allow ||
                rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                rule.PropagationFlags != PropagationFlags.None ||
                (rule.FileSystemRights & ~FileSystemRights.Synchronize) != (rights & ~FileSystemRights.Synchronize))
                throw new IOException("Portal directory ACL differs from the dedicated ownership contract: " + path);
        }
        if (seen.Count != expected.Count) throw new IOException("Portal directory ACL is incomplete: " + path);
    }

    private static void RequirePrivateEntries(string appRoot)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(PrivateRoot(appRoot)))
        {
            var name = Path.GetFileName(path);
            if ((!Same(name, "owner.json") && !Same(name, "writer.lock")) || !ExistsPlain(path, false))
                throw new IOException("Unexpected private portal entry; no files were adopted: " + path);
        }
    }

    private static void RequireEmptyPrivateState(string appRoot)
    {
        RequirePortalAcl(PrivateRoot(appRoot), webReadable: false);
        RequirePrivateEntries(appRoot);
        if (ExistsPlain(OwnerPath(appRoot), false) || ExistsPlain(ContentRoot, true))
            throw new IOException("Incomplete portal state has unexpected ownership/content.");
        var writer = Path.Combine(PrivateRoot(appRoot), "writer.lock");
        if (ExistsPlain(writer, false) && new FileInfo(writer).Length != 0)
            throw new IOException("Unowned portal writer evidence is not empty.");
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        DeploymentPathSafety.Normalize(path);
        var temp = DeploymentPathSafety.Normalize(path + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static void SaveOwner(string appRoot, Owner owner) =>
        WriteAtomic(OwnerPath(appRoot), JsonSerializer.SerializeToUtf8Bytes(owner, JsonOptions));

    private static Catalog ReadOwnedCatalog(Owner owner, string root)
    {
        var path = Path.Combine(root, "websites.json");
        if (!ExistsPlain(path, false) || new FileInfo(path).Length is <= 0 or > 1024 * 1024)
            throw new IOException("Portal catalog is missing or its size is invalid.");
        var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(path), JsonOptions);
        if (catalog is null || catalog.Schema != 1 || catalog.PortalId != owner.Token || catalog.Sites is null)
            throw new IOException("Portal content does not match the private ownership receipt.");
        return catalog;
    }

    private static string RequireOwnedDirectory()
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(ContentRoot);
        RequirePortalAcl(root, webReadable: true);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "index.html", "web.config", "websites.json", "logo.png" };
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            if (!allowed.Contains(Path.GetFileName(entry)) || !ExistsPlain(entry, directory: false))
                throw new IOException("Unexpected entry in portal content folder; no existing files will be overwritten.");
        return root;
    }

    private static Catalog RequireOwnedContent(Owner owner)
    {
        var root = RequireOwnedDirectory();
        foreach (var name in new[] { "index.html", "web.config", "websites.json" })
            if (!ExistsPlain(Path.Combine(root, name), directory: false))
                throw new IOException("Portal content is incomplete: " + name);
        return ReadOwnedCatalog(owner, root);
    }

    // Only while BOTH IIS identities are absent. An incomplete receipt is not
    // permission to overwrite arbitrary files or adopt a directory of unknown
    // origin. Legacy receipts require their token-bearing catalog; the V419
    // durable preparation receipt permits a partially written known asset set.
    private static void RequirePreparedContent(Owner owner)
    {
        if (owner.SiteId > 0) { _ = RequireOwnedContent(owner); return; }
        if (owner.Enabled) throw new IOException("Incomplete portal receipt cannot be enabled.");
        if (!ExistsPlain(ContentRoot, true))
        {
            if (owner.PendingSiteId <= 0) throw new IOException("Legacy incomplete receipt has no owned content.");
            return;
        }
        var root = RequireOwnedDirectory();
        void KnownAsset(string name, string expected)
        {
            var path = Path.Combine(root, name);
            if (!ExistsPlain(path, false)) return;
            var bytes = Encoding.UTF8.GetBytes(expected);
            if (new FileInfo(path).Length != bytes.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                throw new IOException("Incomplete portal contains an unexpected asset: " + name);
        }
        KnownAsset("index.html", WebsitePortalPage.Html);
        KnownAsset("web.config", WebsitePortalPage.Config);
        if (ExistsPlain(Path.Combine(root, "websites.json"), false)) _ = ReadOwnedCatalog(owner, root);
        else if (owner.PendingSiteId <= 0)
            throw new IOException("Legacy portal receipt has no matching public catalog; manual ownership review required.");
        var logo = Path.Combine(root, "logo.png");
        if (ExistsPlain(logo, false))
        {
            using var stream = File.OpenRead(logo);
            if (stream.Length is < 8 or > 4 * 1024 * 1024) throw new IOException("Incomplete portal has an invalid logo.");
            Span<byte> signature = stackalloc byte[8];
            stream.ReadExactly(signature);
            if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new IOException("Incomplete portal contains an unexpected logo.");
        }
    }

    private static string TopologyFingerprint(IisUtilityManagementEngine.Snapshot config)
    {
        // Exclude the intended portal only. Independent interrupted commits
        // can be resumed only if every other site's identity/bindings/apps and
        // pool runtime still match the approved pre-commit topology.
        var sites = config.Inventory.Sites.Where(s => !Same(s.Name, SiteName))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new { s.Name, s.Id, Bindings = s.Bindings.Order(StringComparer.Ordinal).ToArray(),
                Applications = s.Applications.Order(StringComparer.Ordinal).ToArray(), s.HasSingleRoot }).ToArray();
        var pools = config.Inventory.Pools.Where(p => !Same(p, PoolName)).Order(StringComparer.OrdinalIgnoreCase)
            .Select(p => new { Name = p, Runtime = config.PoolRuntimes.GetValueOrDefault(p) }).ToArray();
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { sites, pools })));
    }

    private static Owner CompleteOwner(Owner owner, long id) =>
        owner with { SiteId = id, PendingSiteId = 0, PendingTopology = null, PendingBackup = null };

    private static Owner ExistingOwner(Owner owner, IisUtilityManagementEngine.Snapshot config,
        IReadOnlyList<IisSiteInfo> sites)
    {
        if (owner.SiteId > 0)
        {
            RequireOwned(owner, config, sites);
            return owner;
        }
        if (owner.PendingSiteId <= 0 || owner.PendingTopology is null || owner.Enabled ||
            TopologyFingerprint(config) != owner.PendingTopology)
            throw new IOException("Incomplete live portal identity is not proven. A legacy or relocated-port commit cannot be adopted automatically. Inspect the retained receipt and IIS backup.");
        var completed = CompleteOwner(owner, owner.PendingSiteId);
        RequireOwned(completed, config, sites);
        return completed;
    }

    private static void RequireOwned(Owner owner, IisUtilityManagementEngine.Snapshot config,
        IReadOnlyList<IisSiteInfo> sites)
    {
        if (owner.SiteId <= 0) throw new IOException("Incomplete portal creation receipt. Inspect IIS and the retained safety backup; no automatic adoption.");
        _ = RequireOwnedContent(owner);
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(ContentRoot);
        var target = config.Inventory.Sites.Where(s => Same(s.Name, SiteName)).ToArray();
        var actual = sites.Where(s => Same(s.Name, SiteName)).ToArray();
        if (target.Length != 1 || target[0].Id != owner.SiteId || !target[0].HasSingleRoot ||
            actual.Length != 1 || !Same(actual[0].AppPool, PoolName) ||
            !IisProfileBinding.SameRoot(actual[0].PhysicalPath, root) ||
            !config.PoolRuntimes.TryGetValue(PoolName, out var runtime) || runtime != "" ||
            target[0].Bindings.Length != 1 || !Same(target[0].Bindings[0], "http/*:80:") ||
            config.HttpBindings.Count(b => IisPortSafety.ParseBinding(b.Site, "", b.Protocol + "/" + b.Information)?.Port == Port) != 1)
            throw new IOException("Portal IIS identity, root, pool or exclusive port 80 differs from its ownership receipt.");
        if (config.Inventory.Sites.Any(s => s.Id != owner.SiteId && s.Applications.Any(a =>
            a.Contains(" | Pool: " + PoolName + " | ", StringComparison.OrdinalIgnoreCase))))
            throw new IOException("Portal pool is no longer dedicated.");
    }

    internal string InspectRecoveryEvidence(IisLiveInventory.Observation observation)
    {
        if (!observation.Fresh) throw new IOException("Refresh IIS before inspecting recovery evidence.");
        return _management.DescribePortalRecoveryEvidence(observation.Configuration);
    }

    internal Plan Prepare(IisLiveInventory.Observation observation)
    {
        if (!observation.Fresh) throw new IOException("IIS inventory is stale; refresh before reviewing a portal plan.");
        IisUtilityManagementEngine.RequireCurrent(observation.Configuration);
        var owner = ReadOwner(appRoot);
        var sitePresent = observation.Configuration.Inventory.Sites.Any(s => Same(s.Name, SiteName));
        var poolPresent = observation.Configuration.Inventory.Pools.Any(p => Same(p, PoolName));
        if (owner is not null && (sitePresent || poolPresent))
        {
            _ = ExistingOwner(owner, observation.Configuration, observation.Sites);
            var recovery = _management.ReviewPortalRecovery(observation.Configuration, relocation: false);
            var existingDescription = (owner.SiteId == 0 ? "Resume the verified prepared independent portal identity at " :
                "Start / refresh the existing owned Website Portal at ") + Address +
                "\r\nNo other website binding is changed.\r\n\r\n" + recovery.Detail;
            return new(observation, owner, null, null, existingDescription, recovery);
        }

        // A pre-commit interrupted installation can be resumed with a
        // verified receipt and absent IIS identities, without deleting evidence.
        var emptyPrivate = false;
        if (owner is not null) RequirePreparedContent(owner);
        else
        {
            if (sitePresent || poolPresent || ExistsPlain(ContentRoot, directory: true))
                throw new IOException("Portal name, pool or content exists without a verified owner. Review manually; nothing is adopted or overwritten.");
            if (ExistsPlain(PrivateRoot(appRoot), directory: true))
            {
                RequireEmptyPrivateState(appRoot);
                emptyPrivate = true;
            }
        }
        if (observation.PortError is not null || !observation.ListenersKnown || observation.Reservations is null)
            throw new IOException("TCP / HTTP.sys ownership is unverified. Portal port 80 cannot be allocated.");

        var at80 = observation.Configuration.HttpBindings.Select(b =>
            (Target: b, Endpoint: IisPortSafety.ParseBinding(b.Site, "", b.Protocol + "/" + b.Information)
                ?? throw new IOException("Invalid HTTP binding."))).Where(b => b.Endpoint.Port == Port).ToArray();
        var listening = observation.Listeners.Any(l => l.Port == Port);
        Move? move = null;
        if (at80.Length != 0)
        {
            // Moving one identified ordinary HTTP binding is the reviewed
            // operation. Never displace ambiguous, HTTPS or non-IIS owners.
            if (at80.Length != 1 || at80[0].Endpoint.Protocol != "http")
                throw new IOException("Port 80 has multiple or non-HTTP IIS bindings. Resolve these explicitly in IIS Utility.");
            var old = at80[0];
            var sites = observation.Sites.Where(s => Same(s.Name, old.Target.Site)).ToArray();
            if (sites.Length != 1 || sites[0].State is not ("Started" or "Stopped") ||
                (listening && sites[0].State != "Started"))
                throw new IOException("Port 80 listener ownership or website state is ambiguous.");
            if (!IisProfileBinding.HttpBindings(sites[0]).Any(b => Same(BindingText(b.Ip, b.Port, b.Host), old.Target.Information)))
                throw new IOException("Port 80 binding is not independently observed.");
            var replacement = observation.SuggestPort(8080)
                ?? throw new IOException("No verified replacement port is available in 8080–8999.");
            move = new(old.Target, old.Endpoint.Ip, replacement, old.Endpoint.Host, sites[0].State);
        }
        else if (listening)
            throw new IOException("Port 80 has an active listener without an identified IIS binding. GWD will not stop or move another service.");

        var recoveryReview = _management.ReviewPortalRecovery(observation.Configuration, move is not null);
        var description = (owner is null ? (emptyPrivate ? "Resume empty protected preparation for" : "Create") :
            owner.SiteId == 0 ? "Resume the incomplete owned" : "Recreate the owned") +
            " dedicated static Website Portal at " + Address + "\r\nContent: " + ContentRoot +
            "\r\nIIS site: " + SiteName + "\r\nApplication pool: " + PoolName +
            "\r\nPublic catalog: IIS website names, configured HTTP(S) bindings and observed IIS state. No credentials or file paths.";
        if (move is not null)
            description += "\r\n\r\nPORT 80 RELOCATION — requires approval:\r\n" + move.Original.Site +
                "\r\nOld: " + move.Original.Information + "\r\nNew: " + BindingText(move.Ip, move.Port, move.Host) +
                "\r\nExisting site state: " + move.State +
                "\r\nExisting requests on the old port may be interrupted. The old URL changes; clients/bookmarks and saved project profiles may need updating. No files or database are moved.";
        else description += "\r\n\r\nNo IIS binding occupies port 80.";
        if (observation.HasReservation(Port))
            description += "\r\nHTTP.sys URL reservation detected (not proof of a conflict). Final listener/configuration verification is required.";
        description += "\r\n\r\n" + recoveryReview.Detail;
        return new(observation, null, owner, move, description, recoveryReview, emptyPrivate);
    }

    private async Task RequireStaticFeaturesAsync(CancellationToken ct)
    {
        var missing = await new InitialIisFeatureEvidence().CheckAsync(
            IisHostingContract.For(TechnologyBuildStrategy.StaticCopy).RequiredFeatures,
            (feature, token) => runner.RunAsync("dism.exe", "/Online /Get-FeatureInfo /FeatureName:" + feature + " /English",
                ct: token, timeout: TimeSpan.FromSeconds(60)), false, runner.Report, ct);
        if (missing is not null) throw new IOException("Required IIS static website feature is not verified: " + missing +
            ". Enable it explicitly in the existing IIS prerequisite utility.");
    }

    private async Task<(IisUtilityManagementEngine.Snapshot Config, IReadOnlyList<IisSiteInfo> Sites,
        IReadOnlyList<IisAppPoolInfo> Pools)> ReadCurrentAsync(CancellationToken ct)
    {
        var config = await _management.CaptureAsync(ct);
        var sites = await _environment.ListIisSitesAsync(ct);
        var pools = await _environment.ListIisAppPoolsAsync(ct);
        IisUtilityManagementEngine.RequireCurrent(config);
        return (config, sites, pools);
    }

    // Caller owns the existing GWD global utility mutation lease. No actual
    // service/port changes take place before the reviewed plan is accepted.
    internal async Task<StartResult> StartAsync(Plan plan, byte[]? logo, CancellationToken ct)
    {
        // The global operation gate is already owned by the UI. Hold the
        // portal namespace and all reviewed recovery locks until all content,
        // configuration, runtime and ownership writes have finished.
        using var operation = _management.AcquirePortalOperation(plan.Observation.Configuration,
            plan.Relocation is not null, plan.Recovery, ct);
        await RequireStaticFeaturesAsync(ct);
        operation.Require(_management, plan.Observation.Configuration, plan.Relocation is not null);
        FileStream? writer = null;
        Owner? owner = null;
        IisUtilityManagementEngine.Change? relocated = null;
        try
        {
            if (plan.Existing is null)
            {
                // Engine performs native namespace/port preflight and verified
                // configuration backup BEFORE invoking this content callback.
                var created = await _management.CreateWebsitePortalAsync(plan.Observation.Configuration, plan.Relocation,
                    operation, (id, backup) =>
                    {
                        if (plan.ReusableContent is null)
                        {
                            if (ReadOwner(appRoot) is not null || ExistsPlain(ContentRoot, true) ||
                                ExistsPlain(PrivateRoot(appRoot), true) != plan.EmptyPrivateState)
                                throw new IOException("Portal preparation state changed after review.");
                            if (plan.EmptyPrivateState) RequireEmptyPrivateState(appRoot);
                            else SecureNewDirectory(PrivateRoot(appRoot), webReadable: false);
                        }
                        writer = OpenWriter(appRoot);
                        var existing = ReadOwner(appRoot);
                        if (existing != plan.ReusableContent)
                            throw new IOException("Portal ownership changed after review.");
                        if (existing is not null) RequirePreparedContent(existing);
                        else if (ExistsPlain(ContentRoot, true))
                            throw new IOException("Unowned portal directory appeared after review.");
                        var preparedOwner = (existing ?? new Owner(Guid.NewGuid().ToString("N"), 0, false)) with
                        {
                            SiteId = 0, Enabled = false, PendingSiteId = id, PendingBackup = backup,
                            PendingTopology = plan.Relocation is null ? TopologyFingerprint(plan.Observation.Configuration) : null
                        };
                        // Durable receipt before creating public files, including
                        // the site ID selected before the native transaction.
                        owner = preparedOwner;
                        SaveOwner(appRoot, preparedOwner);
                        if (!ExistsPlain(ContentRoot, true)) SecureNewDirectory(ContentRoot, webReadable: true);
                        RequirePreparedContent(preparedOwner);
                        InstallAssets(logo);
                        var sites = plan.Observation.Sites.Select(s =>
                            plan.Relocation is { } move && Same(s.Name, move.Original.Site)
                                ? s with { Bindings = string.Join(",", s.Bindings.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .Select(b => Same(b, move.Original.Protocol + "/" + move.Original.Information)
                                        ? "http/" + BindingText(move.Ip, move.Port, move.Host) : b)) }
                                : s).ToArray();
                        WriteCatalog(preparedOwner, sites, DateTimeOffset.UtcNow);
                        _ = RequireOwnedContent(preparedOwner);
                    }, ct);
                var committedOwner = CompleteOwner(owner ?? throw new IOException("Portal preparation receipt was not created."), created.SiteId);
                SaveOwner(appRoot, committedOwner);
                owner = committedOwner;
                if (plan.Relocation is { } changed)
                    relocated = new("edit-binding", Site: changed.Original.Site, SiteId: changed.Original.SiteId,
                        Ip: changed.Ip, Port: changed.Port, Host: changed.Host, Bindings: [changed.Original]);
                runner.Report("[PORTAL] Portal configuration committed; safety backup: " + created.Backup);
            }
            else
            {
                writer = OpenWriter(appRoot);
                var existing = ReadOwner(appRoot) ?? throw new IOException("Portal ownership disappeared.");
                if (existing != plan.Existing) throw new IOException("Portal ownership changed after review.");
                var verifiedOwner = ExistingOwner(existing, plan.Observation.Configuration, plan.Observation.Sites);
                await _management.CheckWebsitePortalNamespaceAsync(plan.Observation.Configuration, verifiedOwner.SiteId, ct);
                operation.Require(_management, plan.Observation.Configuration, false);
                if (existing.SiteId == 0)
                {
                    SaveOwner(appRoot, verifiedOwner);
                    runner.Report("[PORTAL] Resumed a prepared independent IIS identity after exact topology verification.");
                }
                owner = verifiedOwner;
                InstallAssets(logo);
            }

            var activeOwner = owner ?? throw new IOException("Portal ownership receipt was not established.");
            var current = await ReadCurrentAsync(ct);
            operation.Require(_management, current.Config, operation.Relocation);
            RequireOwned(activeOwner, current.Config, current.Sites);
            WriteCatalog(activeOwner, current.Sites, DateTimeOffset.UtcNow);
            await _management.SetWebsitePortalRuntimeAsync(current.Config, activeOwner.SiteId, start: true, operation, ct);
            var running = await ReadCurrentAsync(ct);
            operation.Require(_management, running.Config, operation.Relocation);
            RequireOwned(activeOwner, running.Config, running.Sites);
            if (running.Sites.Single(s => Same(s.Name, SiteName)).State != "Started" ||
                running.Pools.Single(p => Same(p.Name, PoolName)).State != "Started")
                throw new IOException("Portal site/pool startup is not verified.");
            WriteCatalog(activeOwner, running.Sites, DateTimeOffset.UtcNow);
            await VerifyHttpAsync(activeOwner, ct);
            await _management.SetWebsitePortalAutostartAsync(running.Config, activeOwner.SiteId, enabled: true, operation, ct);
            SaveOwner(appRoot, activeOwner with { Enabled = true });
            runner.Report("[PORTAL] Verified local HTTP catalog and startup. IIS state is not application health.");
            return new("Website Portal is available at " + Address, relocated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No global restore, no orphan marker removal, no adoption of
            // an uncertain relocated-site transaction. Retain the receipt.
            runner.Report("[PORTAL] Operation blocked or incomplete; see retained evidence and exact error.");
            throw new IOException(SecretRedactor.Redact(ex.Message), ex);
        }
        finally { writer?.Dispose(); }
    }

    internal async Task StopAsync(CancellationToken ct)
    {
        var current = await ReadCurrentAsync(ct);
        using var operation = _management.AcquirePortalOperation(current.Config, relocation: false, reviewed: null, ct);
        using var writer = OpenWriter(appRoot);
        var owner = ReadOwner(appRoot) ?? throw new IOException("No owned Website Portal exists.");
        RequireOwned(owner, current.Config, current.Sites);
        await _management.CheckWebsitePortalNamespaceAsync(current.Config, owner.SiteId, ct);
        operation.Require(_management, current.Config, false);
        await _management.SetWebsitePortalAutostartAsync(current.Config, owner.SiteId, enabled: false, operation, ct);
        SaveOwner(appRoot, owner with { Enabled = false });
        var next = await ReadCurrentAsync(ct);
        operation.Require(_management, next.Config, false);
        RequireOwned(owner, next.Config, next.Sites);
        await _management.SetWebsitePortalRuntimeAsync(next.Config, owner.SiteId, start: false, operation, ct);
        runner.Report("[PORTAL] Portal stopped; its configuration, files and port 80 reservation remain. Other sites were not changed.");
    }

    private static void InstallAssets(byte[]? logo)
    {
        WriteAtomic(Path.Combine(ContentRoot, "index.html"), Encoding.UTF8.GetBytes(WebsitePortalPage.Html));
        WriteAtomic(Path.Combine(ContentRoot, "web.config"), Encoding.UTF8.GetBytes(WebsitePortalPage.Config));
        if (logo is not null) WriteAtomic(Path.Combine(ContentRoot, "logo.png"), logo);
    }

    private static PublicBinding? PublicEndpoint(IisPortSafety.Binding endpoint)
    {
        var ip = endpoint.Ip;
        if (ip is "" or "*" or "0.0.0.0" or "[::]") ip = "";
        else if (IPAddress.TryParse(ip.Trim('[', ']'), out var address))
            ip = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
        else return null;
        var host = endpoint.Host;
        if (host.Length != 0 && Uri.CheckHostName(host) != UriHostNameType.Dns) return null;
        return new(endpoint.Protocol, ip, endpoint.Port, host);
    }

    private static Catalog BuildCatalog(Owner owner, IEnumerable<IisSiteInfo> sites, DateTimeOffset observed)
    {
        var publicSites = sites.Where(s => !Same(s.Name, SiteName))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(s =>
                new PublicSite(s.Name, s.State is "Started" or "Stopped" ? s.State : "Unknown",
                    IisPortSafety.ParseBindings(new[] { s }).Select(PublicEndpoint).OfType<PublicBinding>()
                        .Distinct().OrderBy(b => b.Scheme).ThenBy(b => b.Port).ThenBy(b => b.Host).ToArray())).ToArray();
        var logoPath = Path.Combine(ContentRoot, "logo.png");
        var hasLogo = ExistsPlain(logoPath, false);
        var logoVersion = hasLogo ? File.GetLastWriteTimeUtc(logoPath).Ticks.ToString("X", CultureInfo.InvariantCulture) : "";
        return new Catalog(1, owner.Token, observed, hasLogo, logoVersion, publicSites);
    }

    private static bool CatalogNeedsWrite(Catalog previous, Catalog next)
    {
        var age = next.ObservedUtc - previous.ObservedUtc;
        if (age < TimeSpan.Zero) return false;
        return age >= TimeSpan.FromSeconds(25) || previous.Logo != next.Logo ||
            previous.LogoVersion != next.LogoVersion ||
            JsonSerializer.Serialize(previous.Sites, JsonOptions) != JsonSerializer.Serialize(next.Sites, JsonOptions);
    }

    private static void WriteCatalog(Owner owner, IEnumerable<IisSiteInfo> sites, DateTimeOffset observed, Catalog? previous = null)
    {
        var catalog = BuildCatalog(owner, sites, observed);
        if (previous is not null && !CatalogNeedsWrite(previous, catalog)) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, JsonOptions);
        if (bytes.Length > 1024 * 1024) throw new IOException("Portal catalog exceeds the supported size.");
        WriteAtomic(Path.Combine(ContentRoot, "websites.json"), bytes);
    }

    private static async Task VerifyHttpAsync(Owner owner, CancellationToken ct)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };
        Exception? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var page = await client.GetStringAsync("http://127.0.0.1/", ct);
                var json = await client.GetStringAsync("http://127.0.0.1/websites.json?verify=" + Guid.NewGuid().ToString("N"), ct);
                var catalog = JsonSerializer.Deserialize<Catalog>(json, JsonOptions);
                if (!page.Contains("id=\"gwd-portal\"", StringComparison.Ordinal) || catalog is null ||
                    catalog.PortalId != owner.Token || catalog.Schema != 1)
                    throw new IOException("Port 80 did not return this portal's own page and catalog.");
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
                await Task.Delay(500, ct);
            }
        }
        throw new IOException("Portal HTTP readback failed.", last);
    }

    // Invoked only by the existing process-wide IIS monitor. A stopped portal,
    // a stale inventory, or an unowned/changed website is never written.
    internal static void TryPublishObservation(string appRoot, IisLiveInventory.Observation observation)
    {
        if (!observation.Fresh || !File.Exists(OwnerPath(appRoot))) return;
        try
        {
            var owner = ReadOwner(appRoot);
            if (owner is not { Enabled: true, SiteId: > 0 }) return;
            RequireOwned(owner, observation.Configuration, observation.Sites);
            if (observation.Sites.Single(s => Same(s.Name, SiteName)).State != "Started") return;
            var checkedAt = observation.CheckedAt.ToUniversalTime();
            var previous = RequireOwnedContent(owner);
            // No lock acquisition or additional recovery scan for an unchanged
            // catalog within the existing heartbeat interval.
            if (!CatalogNeedsWrite(previous, BuildCatalog(owner, observation.Sites, checkedAt))) return;

            var engine = new IisUtilityManagementEngine(new CommandRunner(), appRoot);
            // Non-waiting file leases; concurrent deployment/portal work causes
            // this advisory refresh to yield. Do not write to a recovering scope.
            using var operation = engine.AcquirePortalOperation(observation.Configuration, relocation: false,
                reviewed: null, CancellationToken.None);
            using var writer = OpenWriter(appRoot);
            var current = ReadOwner(appRoot);
            if (current != owner) return;
            RequireOwned(owner, observation.Configuration, observation.Sites);
            engine.RequireCatalogNamespace(observation.Configuration, owner.SiteId);
            operation.Require(engine, observation.Configuration, false);
            previous = RequireOwnedContent(owner);
            WriteCatalog(owner, observation.Sites, checkedAt, previous);
        }
        catch (Exception) { /* Retain the previous catalog, whose timestamp exposes staleness. */ }
    }
}
