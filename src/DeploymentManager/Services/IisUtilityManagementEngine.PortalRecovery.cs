namespace GenericWeb.DeploymentManager.Services;

internal sealed partial class IisUtilityManagementEngine
{
    // An independent portal does not recover other deployments. Retain the
    // general IIS recovery policy unchanged; only direct identities and
    // live operation locks are consulted by this utility.
    private sealed record PortalScope(string[] Keys, string[] Roots, string[] WritableRoots);

    internal sealed class PortalOperation : IDisposable
    {
        private readonly IisUtilityManagementEngine _engine;
        private readonly List<FileStream> _handles;
        private readonly HashSet<string> _heldKeys;
        private readonly PortalScope _scope;
        private readonly WebsitePortalService.Move? _move;
        private readonly bool _catalogOnly;
        private bool _disposed;
        internal bool Relocation => _move is not null;

        private PortalOperation(IisUtilityManagementEngine engine, List<FileStream> handles,
            HashSet<string> heldKeys, PortalScope scope, WebsitePortalService.Move? move, bool catalogOnly)
        {
            _engine = engine; _handles = handles; _heldKeys = heldKeys;
            _scope = scope; _move = move; _catalogOnly = catalogOnly;
        }

        internal void Require(IisUtilityManagementEngine engine, Snapshot snapshot, bool relocation)
        {
            if (_disposed || !ReferenceEquals(_engine, engine) || relocation != Relocation ||
                _handles.Count == 0 || _handles.Any(h => h.SafeFileHandle.IsClosed || h.SafeFileHandle.IsInvalid))
                throw new IOException("Website Portal operation no longer owns its approved locks.");
            RequireCurrent(snapshot);
            var current = engine.BuildPortalScope(snapshot, _move);
            if (!_scope.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(current.Keys) ||
                !_scope.Roots.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(current.Roots) ||
                (!_catalogOnly && !LiveConfigurationKeys(snapshot).All(_heldKeys.Contains)))
                throw new IOException("IIS target identity changed during the portal operation. Refresh and retry.");
            engine.RequireDirectPortalSafety(current);
        }

        internal void RequireMutation(IisUtilityManagementEngine engine, Snapshot snapshot, WebsitePortalService.Move? move)
        {
            if (_catalogOnly || _move != move)
                throw new IOException("Portal configuration mutation does not match the approved operation.");
            Require(engine, snapshot, move is not null);
        }

        internal void RequireControl(IisUtilityManagementEngine engine, Snapshot snapshot)
        {
            if (_catalogOnly) throw new IOException("Catalog lease cannot change IIS configuration.");
            Require(engine, snapshot, Relocation);
        }

        internal static PortalOperation Acquire(IisUtilityManagementEngine engine, Snapshot snapshot,
            WebsitePortalService.Move? move, CancellationToken ct, bool catalogOnly)
        {
            if (catalogOnly && move is not null)
                throw new IOException("Catalog refresh cannot relocate a website binding.");
            ct.ThrowIfCancellationRequested();
            RequireCurrent(snapshot);
            var scope = engine.BuildPortalScope(snapshot, move);
            engine.RequireDirectPortalSafety(scope);
            // applicationHost.config is shared across GWD instances. Preserve
            // existing live configuration lock coordination for mutations.
            // These are exclusive handles, NOT historical recovery checks.
            var keys = scope.Keys.Concat(catalogOnly ? Array.Empty<string>() : LiveConfigurationKeys(snapshot))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var handles = new List<FileStream>();
            try
            {
                var lockRoot = DeploymentPathSafety.Normalize(PortalLockRoot());
                Directory.CreateDirectory(lockRoot);
                void Lock(string path)
                {
                    ct.ThrowIfCancellationRequested();
                    handles.Add(new FileStream(DeploymentPathSafety.Normalize(path), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None));
                }
                foreach (var key in keys.Order(StringComparer.Ordinal))
                    Lock(Path.Combine(lockRoot, key + ".lock"));
                foreach (var root in scope.WritableRoots.Order(StringComparer.OrdinalIgnoreCase))
                    Lock(root + ".gwd.lock");
                // Keep physical coordination with active deployment/cleanup.
                // Do not read the drive-wide historical unresolved marker.
                foreach (var volume in scope.Roots.Select(x => Path.GetPathRoot(x)!)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
                    Lock(Path.Combine(volume, ".gwd-content.lock"));
                var operation = new PortalOperation(engine, handles, keys, scope, move, catalogOnly);
                operation.Require(engine, snapshot, move is not null);
                return operation;
            }
            catch
            {
                foreach (var handle in handles) { try { handle.Dispose(); } catch { } }
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var handle in _handles)
                try { handle.Dispose(); }
                catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Dispose portal operation lock"); } catch { } }
        }
    }

    private static string PortalLockRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "GenericWeb.DeploymentManager", "TargetLocks");

    private string PortalPrivateRoot() => Path.Combine(appRoot, "WebsitePortal");

    private static IEnumerable<string> LiveConfigurationKeys(Snapshot snapshot) =>
        snapshot.Inventory.Sites.Select(s => PortalRecoveryIsolation.Key("site:" + s.Name))
            .Concat(snapshot.Inventory.Pools.Select(p => PortalRecoveryIsolation.Key("pool:" + p)));

    // Parse the existing complete IIS configuration projection, not saved
    // project profiles. An affected site's pool/path must be unambiguous.
    private static IEnumerable<(string Pool, string Root)> SiteNamespaces(IisGlobalCleanup.Site site)
    {
        foreach (var app in site.Applications)
        {
            const string poolSeparator = " | Pool: ";
            const string pathSeparator = " | ";
            var poolAt = app.IndexOf(poolSeparator, StringComparison.Ordinal);
            var dirsAt = poolAt < 0 ? -1 : app.IndexOf(pathSeparator, poolAt + poolSeparator.Length, StringComparison.Ordinal);
            if (poolAt < 0 || dirsAt < 0)
                throw new IOException("IIS application namespace is ambiguous: " + site.Name);
            var pool = app[(poolAt + poolSeparator.Length)..dirsAt];
            if (string.IsNullOrWhiteSpace(pool)) throw new IOException("IIS application pool is unknown: " + site.Name);
            foreach (var dir in app[(dirsAt + pathSeparator.Length)..].Split("; ", StringSplitOptions.None))
            {
                const string arrow = " => ";
                var at = dir.IndexOf(arrow, StringComparison.Ordinal);
                if (at <= 0 || !dir.StartsWith("/", StringComparison.Ordinal) ||
                    dir.IndexOf(arrow, at + arrow.Length, StringComparison.Ordinal) >= 0)
                    throw new IOException("IIS virtual directory identity is ambiguous: " + site.Name);
                yield return (pool, Environment.ExpandEnvironmentVariables(dir[(at + arrow.Length)..]));
            }
        }
    }

    private PortalScope BuildPortalScope(Snapshot snapshot, WebsitePortalService.Move? move)
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(WebsitePortalService.ContentRoot);
        var state = DeploymentPathSafety.RequireExclusiveLocalTarget(PortalPrivateRoot());
        IisHostingPathPolicy.RequireDedicatedRoot(root);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, state);
        var writable = new[] { root, state };
        var roots = new List<string>(writable);
        var sites = new List<string> { WebsitePortalService.SiteName };
        var pools = new List<string> { WebsitePortalService.PoolName };

        if (move is not null)
        {
            var target = snapshot.Inventory.Sites.SingleOrDefault(s => s.Id == move.Original.SiteId &&
                s.Name.Equals(move.Original.Site, StringComparison.OrdinalIgnoreCase))
                ?? throw new IOException("The approved port-80 website no longer exists.");
            if (target.Name.Equals(WebsitePortalService.SiteName, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The portal cannot relocate its own binding.");
            sites.Add(target.Name);
            var namespaces = SiteNamespaces(target).ToArray();
            if (namespaces.Length == 0) throw new IOException("Port-80 website has no verified application path.");
            foreach (var item in namespaces)
            {
                if (!snapshot.Inventory.Pools.Contains(item.Pool, StringComparer.OrdinalIgnoreCase))
                    throw new IOException("Port-80 website application pool is not verified.");
                // No payload files are written to the relocated website.
                var path = DeploymentPathSafety.RequireExclusiveLocalTarget(item.Root);
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, path);
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(state, path);
                roots.Add(path);
                pools.Add(item.Pool);
            }
        }

        var directRoots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(PortalRecoveryIsolation.DirectKeys(sites, pools, directRoots.SelectMany(PortalRecoveryIsolation.PathAncestors)),
            directRoots, writable);
    }

    // Access errors and malformed direct marker objects fail closed.
    // No directory enumeration of unrelated markers and no journal I/O.
    private static bool DirectMarkerExists(string path)
    {
        DeploymentPathSafety.Normalize(path);
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private void RequireDirectPortalSafety(PortalScope scope)
    {
        PortalRecoveryIsolation.RequireNoDirectMarkers(PortalLockRoot(), scope.Keys, DirectMarkerExists);
        foreach (var root in scope.Roots)
        foreach (var path in PortalRecoveryIsolation.PathAncestors(root))
            if (DirectMarkerExists(path + ".gwd.unresolved"))
                throw new IOException("Recovery evidence directly intersects the portal operation: " + path);
        // Only the two tiny portal-owned directories are written. Check their
        // trees for unsafe entries / nested markers, never scan a hosted app.
        foreach (var root in scope.WritableRoots)
        {
            try
            {
                if ((File.GetAttributes(root) & FileAttributes.Directory) == 0)
                    throw new IOException("Portal namespace is not a directory: " + root);
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            var count = 0;
            void Inspect(string directory)
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > 1000) throw new IOException("Portal directory scope is unexpectedly large.");
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                        Path.GetFileName(path).EndsWith(".gwd.unresolved", StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(path).Equals(".gwd-content.unresolved", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Unsafe portal path or nested recovery marker: " + path);
                    if ((attributes & FileAttributes.Directory) != 0) Inspect(path);
                }
            }
            Inspect(root);
        }
    }

    internal void ReviewPortalScope(Snapshot snapshot, WebsitePortalService.Move? move)
    {
        RequireCurrent(snapshot);
        RequireDirectPortalSafety(BuildPortalScope(snapshot, move));
        RequireCurrent(snapshot);
    }

    // Reuse the monitor's existing configuration snapshot; no extra IIS scan.
    internal void RequireCatalogNamespace(Snapshot snapshot, long portalId)
    {
        RequireCurrent(snapshot);
        foreach (var site in snapshot.Inventory.Sites.Where(s => s.Id != portalId))
        foreach (var item in SiteNamespaces(site))
        {
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(WebsitePortalService.ContentRoot, item.Root);
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(PortalPrivateRoot(), item.Root);
        }
        RequireCurrent(snapshot);
    }

    internal PortalOperation AcquirePortalOperation(Snapshot snapshot, WebsitePortalService.Move? move,
        CancellationToken ct, bool catalogOnly = false) => PortalOperation.Acquire(this, snapshot, move, ct, catalogOnly);
}
