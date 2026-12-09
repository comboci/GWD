namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Do not abandon a live attempt or its handles/journal merely to change
    // the GUI selection. A finished engine is replaced, not reused/reset piecemeal.
    internal bool CanRetireProjectSession => _iisAttempt is not { IsDisposed: false };
}
