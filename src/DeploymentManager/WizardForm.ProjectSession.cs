using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // A session has reference identity even when the same profile is reloaded.
    // The old log destination is retained only for late historical evidence.
    private sealed class ProjectSessionIdentity
    {
        private readonly CancellationTokenSource _lifetime = new();
        private int _retired;
        internal Guid Id { get; } = Guid.NewGuid();
        internal CancellationToken Token { get; }
        internal string? RetiredLogPath;

        internal ProjectSessionIdentity() => Token = _lifetime.Token;

        internal void Retire()
        {
            if (Interlocked.Exchange(ref _retired, 1) != 0) return;
            try { _lifetime.Cancel(); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Cancel project session"); }
            finally { _lifetime.Dispose(); }
        }
    }

    private readonly object _projectSessionGate = new();
    private ProjectSessionIdentity _projectSession = new();
    private volatile bool _projectResetting;
    private readonly bool _startProjectHealth;
    private Action<HealthSnapshot>? _sessionHealthHandler;

    private bool IsCurrentProjectSession(ProjectSessionIdentity session) =>
        ReferenceEquals(Volatile.Read(ref _projectSession), session) && !session.Token.IsCancellationRequested && !_projectResetting && !_ownedResourcesReleased;

    private bool CanStartProjectSwitch() => CanNavigateInteractively() && !_utilityShutdownPending &&
        !HasActiveUtilityWork && _deployment.CanRetireProjectSession;

    private void BindProjectRunner()
    {
        var session = _projectSession;
        _runner.Output += line => AppendProjectSessionLog(session, line);
    }

    private void BindProjectHealthMonitor()
    {
        var session = _projectSession;
        var monitor = _healthMonitor;
        Action<HealthSnapshot> handler = snapshot => OnHealthUpdated(snapshot, session, monitor);
        _sessionHealthHandler = handler;
        monitor.Updated += handler;
        if (_startProjectHealth) monitor.Start();
    }

    private void RetireProjectHealthMonitor()
    {
        if (_sessionHealthHandler is { } handler) _healthMonitor.Updated -= handler;
        _sessionHealthHandler = null;
        _healthMonitor.Dispose();
    }

    private void CreateFreshProjectServices()
    {
        _runner = new CommandRunner();
        BindProjectRunner();
        _environment = new EnvironmentService(_runner, _projectSession.Token);
        _prereq = new PrerequisiteService(_runner);
        _sql = new SqlServerService(_runner, _prereq);
        _deployment = new DeploymentService(_runner, _sql, _appData);
        _remote = new RemoteDeploymentService(_runner, _prereq);
        _healthMonitor = new BackgroundHealthMonitor(_environment, _sql, _profile,
            () => _appData.GetSettings() is { IsReadOnlyFallback: false, AdvancedHealthCheck: true });
        BindProjectHealthMonitor();
    }

    private void AdvanceProjectSession(bool clearLog)
    {
        // Cancel outside the log lock: cancellation callbacks may report output.
        _projectSession.Retire();
        // One ordering boundary for runner output, log rotation and UI backlog.
        lock (_projectSessionGate)
        {
            var previous = _projectSession;
            var next = new ProjectSessionIdentity();
            previous.RetiredLogPath = _logService.LogFile;
            if (clearLog)
            {
                try { _logService.StartNewSession(); }
                catch (Exception ex)
                {
                    // Keep the existing disk evidence even if rotation fails.
                    InternalDiagnostics.Record(ex, "Project session log rotation");
                }
            }
            Volatile.Write(ref _projectSession, next);
            _uiLogLines.Clear();
            _uiLogChars = 0;
            _log.Clear();
            lock (_pendingUiLogSync) { _pendingUiLogLines.Clear(); _droppedUiLogLines = 0; }
        }
    }

    private void AppendProjectSessionLog(ProjectSessionIdentity session, string message)
    {
        lock (_projectSessionGate)
        {
            if (ReferenceEquals(session, _projectSession))
            {
                AppendLog(message);
                return;
            }
            // No old producer can enter the active project's UI/activity queue.
            if (session.RetiredLogPath is not { } path) return;
            try { _logService.WriteRetiredSession(path, session.Id, message); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Retired project session log"); }
        }
    }

    private void ResetProjectHealthHeader()
    {
        _iisHealth.Text = "○ IIS unchecked";
        _sqlHealth.Text = "○ SQL unchecked";
        _httpHealth.Text = "○ HTTP unchecked";
        _healthChecked.Text = "Checked: —";
        foreach (var label in new[] { _iisHealth, _sqlHealth, _httpHealth, _healthChecked })
        {
            label.ForeColor = Color.DimGray;
            _healthTip.SetToolTip(label, "New project session — verification required.");
        }
    }
}
