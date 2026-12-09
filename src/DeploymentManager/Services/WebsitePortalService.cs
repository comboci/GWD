using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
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

    internal sealed record Owner(string Token, long SiteId, bool Enabled);
    internal sealed record Move(IisUtilityManagementEngine.BindingTarget Original, string Ip, int Port,
        string Host, string State);
    internal sealed record Plan(IisLiveInventory.Observation Observation, Owner? Existing, Owner? ReusableContent,
        Move? Relocation, string Description);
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
        if (new FileInfo(path).Length is <= 0 or > 4096) throw new IOException("Portal ownership receipt is invalid.");
        var owner = JsonSerializer.Deserialize<Owner>(File.ReadAllText(path), JsonOptions)
            ?? throw new IOException("Portal ownership receipt is unreadable.");
        if (!Guid.TryParseExact(owner.Token, "N", out _) || owner.SiteId < 0)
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

    private static Catalog RequireOwnedContent(Owner owner)
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(ContentRoot);
        if (!ExistsPlain(root, directory: true)) throw new IOException("Owned portal content folder is missing.");
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "index.html", "web.config", "websites.json", "logo.png" };
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (!allowed.Contains(Path.GetFileName(entry)) || !ExistsPlain(entry, directory: false))
                throw new IOException("Unexpected entry in portal content folder; no existing files will be overwritten.");
        }
        foreach (var name in new[] { "index.html", "web.config", "websites.json" })
            if (!ExistsPlain(Path.Combine(root, name), directory: false)) throw new IOException("Portal content is incomplete: " + name);
        var catalogPath = Path.Combine(root, "websites.json");
        if (new FileInfo(catalogPath).Length is <= 0 or > 1024 * 1024)
            throw new IOException("Portal catalog size is invalid.");
        var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(catalogPath), JsonOptions);
        if (catalog is null || catalog.Schema != 1 || catalog.PortalId != owner.Token || catalog.Sites is null)
            throw new IOException("Portal content does not match the private ownership receipt.");
        return catalog;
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

    internal Plan Prepare(IisLiveInventory.Observation observation)
    {
        if (!observation.Fresh) throw new IOException("IIS inventory is stale; refresh before reviewing a portal plan.");
        IisUtilityManagementEngine.RequireCurrent(observation.Configuration);
        var owner = ReadOwner(appRoot);
        var sitePresent = observation.Configuration.Inventory.Sites.Any(s => Same(s.Name, SiteName));
        var poolPresent = observation.Configuration.Inventory.Pools.Any(p => Same(p, PoolName));
        if (owner is not null && (sitePresent || poolPresent))
        {
            RequireOwned(owner, observation.Configuration, observation.Sites);
            return new(observation, owner, null, null,
                "Start / refresh the existing owned Website Portal at " + Address +
                "\r\nNo other website binding is changed.");
        }

        // After explicit server cleanup, both IIS objects can be absent while
        // the private receipt and exact owned static files remain. Recreate
        // only after a new review. A partial/unknown identity is never adopted.
        if (owner is not null) _ = RequireOwnedContent(owner);
        else if (sitePresent || poolPresent || ExistsPlain(ContentRoot, directory: true) || ExistsPlain(PrivateRoot(appRoot), directory: true))
            throw new IOException("Portal name, pool, content folder or state directory is already present without a verified owner. Review manually; nothing is adopted or overwritten.");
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

        var description = (owner is null ? "Create" : "Recreate the owned") +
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
        return new(observation, null, owner, move, description);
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
        await RequireStaticFeaturesAsync(ct);
        IisUtilityManagementEngine.RequireCurrent(plan.Observation.Configuration);
        if (plan.Existing is null)
        {
            DeploymentPathSafety.RequireExclusiveLocalTarget(ContentRoot);
            IisHostingPathPolicy.RequireDedicatedRoot(ContentRoot);
            await _management.CheckWebsitePortalCreationPathAsync(plan.Observation.Configuration, ct);
            if (plan.ReusableContent is null)
            {
                if (ReadOwner(appRoot) is not null || ExistsPlain(ContentRoot, true) || ExistsPlain(PrivateRoot(appRoot), true))
                    throw new IOException("Portal state changed after review. Refresh before starting.");
                SecureNewDirectory(PrivateRoot(appRoot), webReadable: false);
            }
            else
            {
                var reusable = ReadOwner(appRoot);
                if (reusable != plan.ReusableContent) throw new IOException("Portal ownership changed after review.");
                _ = RequireOwnedContent(reusable!);
            }
        }
        using var writer = OpenWriter(appRoot);
        Owner owner;
        IisUtilityManagementEngine.Change? relocated = null;
        if (plan.Existing is null)
        {
            var existing = ReadOwner(appRoot);
            if (existing != plan.ReusableContent) throw new IOException("Another portal installation owns this state.");
            if (existing is null)
            {
                owner = new(Guid.NewGuid().ToString("N"), 0, false);
                SecureNewDirectory(ContentRoot, webReadable: true);
            }
            else
            {
                _ = RequireOwnedContent(existing);
                owner = existing with { SiteId = 0, Enabled = false };
            }
            SaveOwner(appRoot, owner); // retain incomplete evidence on uncertain creation
            InstallAssets(logo);
            // Initial catalog already reflects the exact approved replacement.
            var sites = plan.Observation.Sites.Select(s =>
                plan.Relocation is { } move && Same(s.Name, move.Original.Site)
                    ? s with { Bindings = string.Join(",", s.Bindings.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(b => Same(b, move.Original.Protocol + "/" + move.Original.Information)
                            ? "http/" + BindingText(move.Ip, move.Port, move.Host) : b)) }
                    : s).ToArray();
            WriteCatalog(owner, sites, DateTimeOffset.UtcNow);
            var created = await _management.CreateWebsitePortalAsync(plan.Observation.Configuration, plan.Relocation, ct);
            owner = owner with { SiteId = created.SiteId };
            SaveOwner(appRoot, owner);
            if (plan.Relocation is { } changed)
                relocated = new("edit-binding", Site: changed.Original.Site, SiteId: changed.Original.SiteId,
                    Ip: changed.Ip, Port: changed.Port, Host: changed.Host, Bindings: [changed.Original]);
            runner.Report("[PORTAL] Portal configuration committed; safety backup: " + created.Backup);
        }
        else
        {
            owner = ReadOwner(appRoot) ?? throw new IOException("Portal ownership disappeared.");
            if (owner != plan.Existing) throw new IOException("Portal ownership changed after review.");
            RequireOwned(owner, plan.Observation.Configuration, plan.Observation.Sites);
            InstallAssets(logo);
        }

        try
        {
            var current = await ReadCurrentAsync(ct);
            RequireOwned(owner, current.Config, current.Sites);
            WriteCatalog(owner, current.Sites, DateTimeOffset.UtcNow);
            await _management.SetWebsitePortalRuntimeAsync(current.Config, owner.SiteId, start: true, ct);
            var running = await ReadCurrentAsync(ct);
            RequireOwned(owner, running.Config, running.Sites);
            if (running.Sites.Single(s => Same(s.Name, SiteName)).State != "Started" ||
                running.Pools.Single(p => Same(p.Name, PoolName)).State != "Started")
                throw new IOException("Portal site/pool startup is not verified.");
            WriteCatalog(owner, running.Sites, DateTimeOffset.UtcNow);
            await VerifyHttpAsync(owner, ct);
            await _management.SetWebsitePortalAutostartAsync(running.Config, owner.SiteId, enabled: true, ct);
            owner = owner with { Enabled = true };
            SaveOwner(appRoot, owner);
            runner.Report("[PORTAL] Verified local HTTP catalog and startup. IIS state is not application health.");
            return new("Website Portal is available at " + Address, relocated);
        }
        catch (Exception ex)
        {
            // Do not automatically restore global IIS configuration or undo a
            // confirmed old-site port change after an uncertain native outcome.
            runner.Report("[PORTAL] Configuration/content retained; inspect site state and safety backup.");
            throw new IOException("Portal startup did not verify. IIS configuration may already have changed; inspect the retained ownership receipt and IIS utility. " +
                SecretRedactor.Redact(ex.Message), ex);
        }
    }

    internal async Task StopAsync(CancellationToken ct)
    {
        using var writer = OpenWriter(appRoot);
        var owner = ReadOwner(appRoot) ?? throw new IOException("No owned Website Portal exists.");
        var current = await ReadCurrentAsync(ct);
        RequireOwned(owner, current.Config, current.Sites);
        await _management.SetWebsitePortalAutostartAsync(current.Config, owner.SiteId, enabled: false, ct);
        SaveOwner(appRoot, owner with { Enabled = false });
        var next = await ReadCurrentAsync(ct);
        RequireOwned(owner, next.Config, next.Sites);
        await _management.SetWebsitePortalRuntimeAsync(next.Config, owner.SiteId, start: false, ct);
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

    private static void WriteCatalog(Owner owner, IEnumerable<IisSiteInfo> sites, DateTimeOffset observed, Catalog? previous = null)
    {
        var publicSites = sites.Where(s => !Same(s.Name, SiteName))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(s =>
                new PublicSite(s.Name, s.State is "Started" or "Stopped" ? s.State : "Unknown",
                    IisPortSafety.ParseBindings(new[] { s }).Select(PublicEndpoint).OfType<PublicBinding>()
                        .Distinct().OrderBy(b => b.Scheme).ThenBy(b => b.Port).ThenBy(b => b.Host).ToArray())).ToArray();
        var logoPath = Path.Combine(ContentRoot, "logo.png");
        var hasLogo = ExistsPlain(logoPath, false);
        var logoVersion = hasLogo ? File.GetLastWriteTimeUtc(logoPath).Ticks.ToString("X", CultureInfo.InvariantCulture) : "";
        var catalog = new Catalog(1, owner.Token, observed, hasLogo, logoVersion, publicSites);
        if (previous is not null)
        {
            var age = observed - previous.ObservedUtc;
            // Do not publish an older observation or rewrite identical content
            // more often than needed for a visible freshness heartbeat.
            if (age < TimeSpan.Zero) return;
            if (age < TimeSpan.FromSeconds(25) && previous.Logo == catalog.Logo &&
                previous.LogoVersion == catalog.LogoVersion &&
                JsonSerializer.Serialize(previous.Sites, JsonOptions) == JsonSerializer.Serialize(publicSites, JsonOptions)) return;
        }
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
            using var writer = OpenWriter(appRoot);
            var owner = ReadOwner(appRoot);
            if (owner is not { Enabled: true, SiteId: > 0 }) return;
            RequireOwned(owner, observation.Configuration, observation.Sites);
            if (observation.Sites.Single(s => Same(s.Name, SiteName)).State != "Started") return;
            IisUtilityManagementEngine.RequireCurrent(observation.Configuration);
            // A short heartbeat lets the browser distinguish stale IIS
            // observations after GWD exits. Never advertise live health.
            var previous = RequireOwnedContent(owner);
            WriteCatalog(owner, observation.Sites, observation.CheckedAt.ToUniversalTime(), previous);
        }
        catch (Exception) { /* Retain the previous catalog, whose timestamp exposes staleness. */ }
    }
}
