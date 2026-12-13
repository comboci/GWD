using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private IisProfileBinding? _savedIisBinding;
    private readonly Label _projectBindingContext = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
        Font = GwdUi.Small, ForeColor = GwdUi.Muted,
        AccessibleName = "Current project, IIS website and HTTP binding"
    };

    private string ProjectBindingCaption()
    {
        var current = IisProfileBinding.From(_profile);
        var project = string.IsNullOrWhiteSpace(current.Application) ? "(no project selected)" : current.Application;
        if (DirectCompileOnly)
            return "Project: " + project + "  |  Compile Only — IIS not used" +
                (_savedIisBinding is { } savedForCompile ? "  |  Saved IIS: " + savedForCompile.Site + " / " + savedForCompile.Endpoint : "");
        var site = string.IsNullOrWhiteSpace(current.Site) ? "(not selected)" : current.Site;
        var text = $"Project: {project}  |  IIS: {site}  |  {current.Endpoint}";
        if (_savedIisBinding is { } saved)
        {
            if (!saved.SameTarget(current) || !saved.MatchesEndpoint(current))
                text += $"  |  Pending target changes (saved: {saved.Site} / {saved.Endpoint})";
        }
        else text += "  |  Not saved";
        if (!IsRemoteTarget && current.SiteSelection != "New" &&
            _liveIisInventory?.Current.Observation is { Fresh: true } observation &&
            !string.IsNullOrWhiteSpace(current.Site))
        {
            var sites = observation.Sites.Where(s => IisProfileBinding.Equal(s.Name, current.Site)).ToArray();
            if (sites.Length == 1 && current.MatchesSite(sites[0]))
            {
                try
                {
                    if (!IisProfileBinding.HttpBindings(sites[0]).Any(current.MatchesEndpoint))
                        text += "  |  Live binding differs — review IIS";
                }
                catch (Exception) { text += "  |  Live binding unverified"; }
            }
            else if (sites.Length == 1) text += "  |  Live site identity differs";
            else if (_savedIisBinding is not null) text += "  |  Live site not uniquely found";
        }
        return text;
    }

    private void RefreshProjectBindingCaption()
    {
        if (IsDisposed || Disposing || _projectBindingContext.IsDisposed) return;
        var caption = ProjectBindingCaption();
        if (_projectBindingContext.Text != caption) _projectBindingContext.Text = caption;
    }

    private IisPortSafety.Binding? ObservedBindingForSave(IisLiveInventory.Observation? observation)
    {
        var saved = _savedIisBinding;
        if (saved is null || _selectedProjectPath is null || IsRemoteTarget ||
            observation is not { Fresh: true } || !_environment.IsLocalTarget(_profile.TargetHost)) return null;
        try
        {
            var candidate = IisProfileBinding.ChooseObserved(saved, IisProfileBinding.From(_profile), observation.Sites);
            return candidate is not null && !saved.MatchesEndpoint(candidate) ? candidate : null;
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException)
        { return null; }
    }

    // Runs only after an explicitly confirmed, verified native edit of the
    // exact old HTTP binding. Other sites and inactive profiles are not written.
    private async Task OnVerifiedUtilityBindingEditAsync(IisUtilityManagementEngine.Change change)
    {
        if (!CanNavigateInteractively() || change.Action != "edit-binding" ||
            change.Bindings is not [var previous] || previous.Protocol != "http" ||
            _savedIisBinding is not { } saved || saved.DefaultSite ||
            !saved.SameTarget(IisProfileBinding.From(_profile))) return;
        var old = IisPortSafety.ParseBinding(previous.Site, "", previous.Protocol + "/" + previous.Information);
        if (old is null || !saved.MatchesEndpoint(old) || previous.SiteId != change.SiteId ||
            !IisProfileBinding.Equal(previous.Site, change.Site)) return;
        var replacement = new IisPortSafety.Binding(change.Site, "", "http", change.Ip, change.Port, change.Host);
        var pending = IisProfileBinding.From(_profile);
        if (saved.MatchesEndpoint(replacement) ||
            (!saved.MatchesEndpoint(pending) && !pending.MatchesEndpoint(replacement))) return;
        await SaveObservedIisBindingAsync(replacement, change.SiteId);
    }

    // Persist only the verified endpoint in the current managed JSON file.
    // Other unsaved edits remain unsaved. The catalog writer enforces the
    // expected on-disk hash; neither IIS nor database is mutated by this save.
    private async Task SaveObservedIisBindingAsync(IisPortSafety.Binding binding, long? expectedSiteId = null)
    {
        if (!CanNavigateInteractively() || _selectedProjectPath is not string path ||
            _savedProfileFileHash is not string expectedHash || _savedIisBinding is not { } saved) return;
        var owner = _profile;
        var pending = IisProfileBinding.From(owner);
        if (!saved.SameTarget(pending) || saved.DefaultSite || saved.SiteSelection == "New" ||
            IsRemoteTarget || !_environment.IsLocalTarget(owner.TargetHost) ||
            !IisProfileBinding.Equal(binding.Site, saved.Site) || binding.Protocol != "http" ||
            binding.Port is < 1 or > 65535 || saved.MatchesEndpoint(binding) ||
            (!saved.MatchesEndpoint(pending) && !pending.MatchesEndpoint(binding))) return;
        var caption = IisProfileBinding.DescribeEndpoint(binding);
        if (MessageBox.Show(this,
            $"Project: {saved.Application}\r\nProfile: {path}\r\nWebsite: {saved.Site}\r\n" +
            $"Saved binding: {saved.Endpoint}\r\nObserved binding: {caption}\r\n\r\n" +
            "Save only this HTTP binding in the selected project's JSON? Other settings, IIS and databases are not changed.",
            "Save verified IIS binding to project", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (!CanNavigateInteractively() || !ReferenceEquals(owner, _profile) ||
            _selectedProjectPath != path || _savedProfileFileHash != expectedHash ||
            !Equals(_savedIisBinding, saved) ||
            !pending.SameTarget(IisProfileBinding.From(owner)) ||
            !pending.MatchesEndpoint(IisProfileBinding.From(owner)) || !DrainSettingsSaves()) return;

        _pageActionRunning = true;
        UpdateNavigationState();
        var persisted = false;
        try
        {
            var stored = await Task.Run(async () =>
            {
                // Capture and compare the current live website, including the
                // physical root and application pool, not just its name/port.
                var manager = new IisUtilityManagementEngine(_runner, _appData.Root);
                var snapshot = await manager.CaptureAsync(CancellationToken.None);
                var sites = await _environment.ListIisSitesAsync();
                var identities = snapshot.Inventory.Sites.Where(s => IisProfileBinding.Equal(s.Name, saved.Site)).ToArray();
                var actual = sites.Where(s => IisProfileBinding.Equal(s.Name, saved.Site)).ToArray();
                if (identities.Length != 1 || actual.Length != 1 || !saved.MatchesSite(actual[0]) ||
                    (expectedSiteId is long id && identities[0].Id != id))
                    throw new IOException("The selected project's live website identity, pool or path changed. Reload and review its IIS settings.");
                var matches = IisProfileBinding.HttpBindings(actual[0]).Where(b =>
                    b.Port == binding.Port && IisProfileBinding.Equal(b.Ip, binding.Ip) &&
                    IisProfileBinding.Equal(b.Host, binding.Host)).ToArray();
                var information = $"{binding.Ip}:{binding.Port}:{binding.Host}";
                if (matches.Length != 1 || snapshot.HttpBindings.Count(b =>
                    b.SiteId == identities[0].Id && b.Protocol == "http" &&
                    IisProfileBinding.Equal(b.Information, information)) != 1)
                    throw new IOException("The selected HTTP binding is no longer uniquely present in IIS. No profile change was made.");
                if (!File.Exists(path) || WorkspaceSynchronizer.Hash(path) != expectedHash)
                    throw new IOException("The profile changed on disk. Reload it before saving the binding.");
                var disk = ReadProjectProfileFile(path);
                var diskBinding = IisProfileBinding.From(disk.Profile);
                if (!saved.SameTarget(diskBinding) || !saved.MatchesEndpoint(diskBinding))
                    throw new IOException("The on-disk profile does not match the reviewed saved binding.");
                disk.Profile.HttpPort = binding.Port;
                disk.Profile.IisBindingIp = binding.Ip;
                disk.Profile.HostHeader = binding.Host;
                IisEndpoint.Validate(disk.Profile);
                IisUtilityManagementEngine.RequireCurrent(snapshot);
                new RecentProjectStore(_appData).Save(path, disk.Profile, disk.SourceLocked, expectedHash);
                var writtenHash = WorkspaceSynchronizer.Hash(path);
                var verified = ReadProjectProfileFile(path);
                VerifyProjectProfile(disk.Profile, disk.SourceLocked, verified);
                if (WorkspaceSynchronizer.Hash(path) != writtenHash)
                    throw new IOException("The profile changed during post-save verification. Reload it.");
                return (Binding: IisProfileBinding.From(verified.Profile),
                    Fingerprint: FingerprintForProfile(verified.Profile, verified.SourceLocked),
                    Hash: writtenHash);
            });
            if (IsDisposed || Disposing || !ReferenceEquals(owner, _profile) || _selectedProjectPath != path) return;
            _savedIisBinding = stored.Binding;
            _savedProfileFingerprint = stored.Fingerprint;
            _savedProfileFileHash = stored.Hash;
            owner.HttpPort = binding.Port;
            owner.IisBindingIp = binding.Ip;
            owner.HostHeader = binding.Host;
            InvalidateIisSelectionEvidence();
            _healthMonitor.ResetForProfile(owner);
            _liveIisInventory?.RequestRefresh();
            persisted = true;
            try
            {
                AppendLog("[PROFILE][IIS] Verified binding-only save for " + saved.Application + " / " + saved.Site +
                    ": " + saved.Endpoint + " -> " + caption + ". Other pending settings were not saved.");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
            { InternalDiagnostics.Record(ex, "Report verified IIS binding save"); }
        }
        catch (Exception ex)
        {
            try
            {
                AppendLog("[PROFILE][IIS] Binding synchronization not verified: " + SecretRedactor.Redact(ex.Message));
            }
            catch (Exception logFailure) when (logFailure is IOException or ObjectDisposedException or UnauthorizedAccessException)
            { InternalDiagnostics.Record(logFailure, "Report unverified IIS binding save"); }
            if (!IsDisposed && !Disposing)
                MessageBox.Show(this, SecretRedactor.Redact(ex.Message) +
                    "\r\nThe profile save was not verified. Inspect/reload the JSON; no IIS change was attempted by this save.",
                    "IIS binding profile save", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _pageActionRunning = false;
            if (!IsDisposed && !Disposing)
            {
                if (persisted && _pageIndex is (3 or 7)) RebuildCurrentPage();
                else UpdateNavigationState();
            }
        }
        if (persisted && !IsDisposed && !Disposing)
            NotifyUi(UiNoticeKind.Info, "Saved IIS binding for " + saved.Application + ": " + caption +
                (ProjectHasUnsavedChanges ? ". Other pending profile changes are still unsaved." : "."));
    }
}
