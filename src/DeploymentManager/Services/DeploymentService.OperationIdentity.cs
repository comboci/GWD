namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private string? _operationManifestDigest;
    // Integrity receipts correlate actual GWD operations. They never supply a
    // missing application's commit, release version or product release manifest.
    private string RequirePublishOperationId()
    {
        if (_iisAttempt is not { IsDisposed: false, Resolved: false } attempt ||
            !Guid.TryParseExact(attempt.Id, "N", out _))
            throw new IOException("Publish integrity evidence requires the actual current operation identity.");
        attempt.AssertOwnership();
        return attempt.Id;
    }
}
