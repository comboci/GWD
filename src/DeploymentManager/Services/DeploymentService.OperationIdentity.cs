using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private string? _operationManifestDigest;
    private readonly AsyncLocal<string?> _standalonePublishOperation = new();
    private static string ReadOperationId(JsonElement receipt, bool pascalCase = false)
    {
        var current = pascalCase ? "OperationId" : "operationId";
        var legacy = pascalCase ? "ReleaseId" : "releaseId";
        var hasCurrent = receipt.TryGetProperty(current, out var operation);
        var hasLegacy = receipt.TryGetProperty(legacy, out var previous);
        var value = hasCurrent ? operation : previous;
        if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "N", out _) ||
            (hasCurrent && hasLegacy && (previous.ValueKind != JsonValueKind.String || previous.GetString() != value.GetString())))
            throw new InvalidDataException("Missing or inconsistent GWD operation identifier.");
        return value.GetString()!;
    }

    // Integrity receipts correlate actual GWD operations. They never supply a
    // missing application's commit, release version or product release manifest.
    private string RequirePublishOperationId()
    {
        if (_standalonePublishOperation.Value is { } standalone && _iisAttempt is not { IsDisposed: false })
            return standalone;
        if (_iisAttempt is not { IsDisposed: false, Resolved: false } attempt ||
            !Guid.TryParseExact(attempt.Id, "N", out _))
            throw new IOException("Publish integrity evidence requires the actual current operation identity.");
        attempt.AssertOwnership();
        return attempt.Id;
    }
}
