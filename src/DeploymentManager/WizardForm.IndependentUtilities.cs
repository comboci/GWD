using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.UI.Utilities;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private IndependentIisUtilityForm? _iisUtilityWindow;
    private WebsitePortalForm? _websitePortalWindow;
    private IndependentSqlUtilityForm? _sqlUtilityWindow;
    private IndependentLogUtilityForm? _logUtilityWindow;
    private bool _utilityMutationRunning;
    private bool _utilityShutdownPending;

    private bool HasActiveUtilityWork =>
        _iisUtilityWindow is { IsDisposed: false, HasPendingWork: true } ||
        _websitePortalWindow is { IsDisposed: false, HasPendingWork: true } ||
        _sqlUtilityWindow is { IsDisposed: false, HasPendingWork: true } ||
        _logUtilityWindow is { IsDisposed: false, HasPendingExport: true };

    // Modeless windows never navigate the Wizard, borrow its profile, or
    // require a source selection. Read-only inspection has its own runners.
    private void OpenIisUtility() => OpenIisUtility(serverMaintenance: false);

    private void OpenIisUtility(bool serverMaintenance)
    {
        if (_ownedResourcesReleased || _utilityShutdownPending || IsDisposed || Disposing) return;
        if (_iisUtilityWindow is { IsDisposed: false } existing)
        {
            if (serverMaintenance) existing.ShowServerMaintenance();
            ActivateUtility(existing);
            return;
        }
        var runner = NewUtilityRunner("IIS");
        var window = new IndependentIisUtilityForm(runner, _appData.Root, CanStartUtilityMutation, RunUtilityMutationAsync);
        if (_liveIisInventory is not null) window.AttachLiveInventory(_liveIisInventory);
        window.AttachProjectBindingContext(ProjectBindingCaption, () => _savedIisBinding);
        window.VerifiedHttpBindingEdited += OnVerifiedUtilityBindingEditAsync;
        window.SessionLogRequested += (_, _) => OpenIndependentLogUtility("IIS");
        _iisUtilityWindow = window;
        window.FormClosed += (_, _) => { if (ReferenceEquals(_iisUtilityWindow, window)) _iisUtilityWindow = null; };
        window.Show(this);
        if (serverMaintenance) window.ShowServerMaintenance();
    }

    private void OpenWebsitePortal()
    {
        if (_ownedResourcesReleased || _utilityShutdownPending || IsDisposed || Disposing) return;
        if (_websitePortalWindow is { IsDisposed: false } existing)
        {
            ActivateUtility(existing);
            return;
        }
        if (_liveIisInventory is null)
        {
            MessageBox.Show(this, "Website Portal requires the local administrative IIS workspace.",
                "Website Portal", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var window = new WebsitePortalForm(NewUtilityRunner("PORTAL"), _appData.Root, _liveIisInventory,
            CanStartUtilityMutation, RunUtilityMutationAsync, DescribePortalRelocationProfiles);
        window.VerifiedHttpBindingEdited += OnVerifiedUtilityBindingEditAsync;
        window.SessionLogRequested += (_, _) => OpenIndependentLogUtility("PORTAL");
        _websitePortalWindow = window;
        window.FormClosed += (_, _) => { if (ReferenceEquals(_websitePortalWindow, window)) _websitePortalWindow = null; };
        window.Show(this);
    }

    private string DescribePortalRelocationProfiles(WebsitePortalService.Move move)
    {
        var old = IisPortSafety.ParseBinding(move.Original.Site, "", move.Original.Protocol + "/" + move.Original.Information);
        if (old is null) return "";
        var entries = new RecentProjectStore(_appData).ListCurrent()
            .Where(x => x.Valid && x.Profile is { TargetMode: "Local Server" } p &&
                _environment.IsLocalTarget(p.TargetHost) && IisProfileBinding.From(p).MatchesEndpoint(old))
            .ToArray();
        if (entries.Length == 0) return "\r\n\r\nNo matching managed project profile found for the old binding.";
        return "\r\n\r\nSaved profiles that still refer to the old binding:\r\n" +
            string.Join("\r\n", entries.Select(x => "• " + x.Profile!.ApplicationName + " / " + x.Name +
                (x.Profile!.UseDefaultIisWebsite ? " — default-site profile requires explicit target migration" : ""))) +
            "\r\nThe active matching non-default profile can be synchronized separately after verified relocation. Other profiles are not rewritten; review them before deployment.";
    }

    private void OpenSqlDatabaseUtility()
    {
        if (_ownedResourcesReleased || _utilityShutdownPending || IsDisposed || Disposing) return;
        SqlUtilityProjectDefaults? CurrentDefaults() => SqlUtilityProjectDefaults.TryCreate(_profile.SnapshotForHealth());
        if (_sqlUtilityWindow is { IsDisposed: false } existing)
        {
            existing.OfferProjectDefaults(CurrentDefaults());
            ActivateUtility(existing);
            return;
        }
        var runner = NewUtilityRunner("SQL");
        var defaults = CurrentDefaults();
        var window = new IndependentSqlUtilityForm(runner, CanStartUtilityMutation, RunUtilityMutationAsync, defaults);
        window.ProjectSettingsRequested += (_, _) => window.OfferProjectDefaults(CurrentDefaults(), requested: true);
        window.SessionLogRequested += (_, _) => OpenIndependentLogUtility("SQL");
        _sqlUtilityWindow = window;
        window.FormClosed += (_, _) => { if (ReferenceEquals(_sqlUtilityWindow, window)) _sqlUtilityWindow = null; };
        window.Show(this);
    }

    private void OpenIndependentLogUtility() => OpenIndependentLogUtility(null);

    private void OpenIndependentLogUtility(string? area)
    {
        if (_ownedResourcesReleased || _utilityShutdownPending || IsDisposed || Disposing) return;
        if (_logUtilityWindow is { IsDisposed: false } existing)
        {
            if (area is not null) existing.ShowCurrentSession(area);
            ActivateUtility(existing);
            return;
        }
        var window = new IndependentLogUtilityForm(_appData.Logs, () => _logService.LogFile);
        _logUtilityWindow = window;
        window.FormClosed += (_, _) => { if (ReferenceEquals(_logUtilityWindow, window)) _logUtilityWindow = null; };
        window.Show(this);
        if (area is not null) window.ShowCurrentSession(area);
    }

    private static void ActivateUtility(Form window)
    {
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
        window.BringToFront();
    }

    private CommandRunner NewUtilityRunner(string area)
    {
        var session = _projectSession;
        var runner = new CommandRunner();
        runner.Output += line => AppendProjectSessionLog(session, "[UTILITY][" + area + "] " + line);
        return runner;
    }

    private bool CanStartUtilityMutation() => !_ownedResourcesReleased && !_utilityShutdownPending &&
        !_diagnosticResetRunning && CanNavigateInteractively();

    // Conservative first-stage coordination: reads remain available during
    // deploy. Any arbitrary SQL script or administrative mutation is exclusive.
    // The global operation lease also coordinates supported GWD processes.
    // Clean IIS already owns that lease; do not acquire it twice.
    private async Task RunUtilityMutationAsync(Func<CancellationToken, Task> work, CancellationToken ct, bool operationOwnsLease)
    {
        if (!CanStartUtilityMutation())
            throw new InvalidOperationException("Deployment or another operation owns the management mutation gate. Read-only utilities remain available.");
        _utilityMutationRunning = true;
        try
        {
            // Yield existing background cleanup to this explicit operator action.
            // Its cross-process operation lease remains the authoritative disk gate.
            _v345CleanupCancellation?.Cancel();
            UpdateNavigationState();
            using var lease = operationOwnsLease ? null : await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, ct);
            ct.ThrowIfCancellationRequested();
            await work(ct);
        }
        finally
        {
            _utilityMutationRunning = false;
            if (!_ownedResourcesReleased && !IsDisposed && !Disposing)
            {
                // Invalidate observations, never change the selected project,
                // credentials, physical root or saved profile from a utility.
                _liveIisInventory?.RequestRefresh();
                InvalidateEnvironmentEvidence();
                InvalidateIisSelectionEvidence();
                InvalidateSqlAdvisory();
                UpdateNavigationState();
            }
        }
    }

    private void CloseIndependentUtilities()
    {
        // Close the operator's windows, not any installed website/service.
        // Drop references as well as controls so SQL credentials, query text,
        // old catalogs and reviewed IIS plans cannot be reused by the next project.
        if (_sqlUtilityWindow is { IsDisposed: false, HasPendingWork: false } sqlWindow) sqlWindow.DiscardProjectSession();
        var windows = new Form?[] { _iisUtilityWindow, _websitePortalWindow, _sqlUtilityWindow, _logUtilityWindow };
        _iisUtilityWindow = null;
        _websitePortalWindow = null;
        _sqlUtilityWindow = null;
        _logUtilityWindow = null;
        foreach (var window in windows)
            if (window is { IsDisposed: false }) window.Dispose();
    }
}
