namespace GenericWeb.DeploymentManager.Services;

// Evidence of files produced by a successful publish, not a release identity.
// Kept outside hosting and backup payloads so their inventories stay immutable.
internal sealed record ApplicationPayloadProof(string Project, string Site, string Pool,
    string Target, string AttemptId, Dictionary<string, string> Inventory);

internal static class ApplicationPayloadProofStore
{
    private sealed record Request(string Id, string Destination, ApplicationPayloadProof Proof, string Stage,
        string StagingRoot, PostSuccessArtifactCleanup.Entry[] Entries, string[] RecoveryMarkers);

    internal static void Enqueue(string appRoot, string destination, ApplicationPayloadProof proof, string stage,
        string stagingRoot, PostSuccessArtifactCleanup.Entry[] entries, string[] recoveryMarkers)
    {
        var root = DeploymentPathSafety.Normalize(Path.Combine(appRoot, "ApplicationPublishProofQueue"));
        Directory.CreateDirectory(root);
        var id = Guid.NewGuid().ToString("N");
        RecoveryPointContract.WriteComplete(Path.Combine(root, id + ".json"),
            new Request(id, destination, proof, stage, stagingRoot, entries, recoveryMarkers));
    }

    private static void RequireScope(string appRoot, Request request)
    {
        if (!Guid.TryParseExact(request.Id, "N", out _) || request.Entries.Length == 0)
            throw new IOException("Invalid publish ownership request.");
        var destination = DeploymentPathSafety.Normalize(request.Destination);
        if (!string.Equals(Path.GetDirectoryName(destination),
            DeploymentPathSafety.Normalize(Path.Combine(appRoot, "ApplicationPayloadProofs")), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Publish proof destination is outside its owned store.");
        var stage = DeploymentPathSafety.RequireExclusiveLocalTarget(request.Stage);
        if (!string.Equals(Path.GetDirectoryName(stage), DeploymentPathSafety.Normalize(request.StagingRoot), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(request.StagingRoot), "Staging", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Publish proof source is not owned staging.");
        DeploymentPathSafety.RequireSeparate(stage, request.Proof.Target);
        foreach (var marker in request.RecoveryMarkers.Append(Path.Combine(request.Proof.Target, ".deployment-incomplete")))
        {
            DeploymentPathSafety.Normalize(marker);
            if (!Directory.Exists(Path.GetDirectoryName(marker))) throw new IOException("Recovery marker parent unavailable.");
            try { _ = File.GetAttributes(marker); throw new IOException("Unresolved recovery evidence; publish proof deferred."); }
            catch (FileNotFoundException) { }
        }
        ApplicationBackupRetention.ValidateSuccessfulAttempt(appRoot, request.Proof);
    }

    internal static bool HasPendingStage(string appRoot, string stage)
    {
        var root = DeploymentPathSafety.Normalize(Path.Combine(appRoot, "ApplicationPublishProofQueue"));
        if (!Directory.Exists(root)) return false;
        foreach (var path in Directory.EnumerateFiles(root, "*.json"))
        {
            using var receipt = RecoveryReceiptLease<Request>.Open(path);
            if (string.Equals(DeploymentPathSafety.Normalize(receipt.Value.Stage),
                DeploymentPathSafety.Normalize(stage), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static async Task RunAsync(string appRoot, Action<string> report, CancellationToken ct)
    {
        var root = DeploymentPathSafety.Normalize(Path.Combine(appRoot, "ApplicationPublishProofQueue"));
        if (!Directory.Exists(root)) return;
        foreach (var path in Directory.EnumerateFiles(root, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var receipt = RecoveryReceiptLease<Request>.Open(path);
                var request = receipt.Value;
                if (Path.GetFileName(path) != request.Id + ".json") throw new IOException("Publish proof receipt identity mismatch.");
                var inventory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["D:."] = "" };
                foreach (var entry in request.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    using (var operation = PostSuccessArtifactCleanup.TryAcquireCleanupLease(appRoot))
                    {
                        if (operation is null) return;
                        using var target = ApplicationBackupRetention.AcquireTargetLease(request.Proof);
                        if (target is null) return;
                        RequireScope(appRoot, request);
                        var file = DeploymentPathSafety.RelativeFile(request.Stage, entry.RelativePath);
                        if (entry.Directory)
                        {
                            if (!Directory.Exists(file)) throw new IOException("Staged publish directory disappeared.");
                            inventory.Add("D:" + entry.RelativePath, "");
                        }
                        else
                        {
                            var observed = PostSuccessArtifactCleanup.Describe(request.Stage, file, false);
                            if (observed.Length != entry.Length || observed.LastWriteTicks != entry.LastWriteTicks)
                                throw new IOException("Publish output changed; ownership proof refused.");
                            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                            var buffer = new byte[128 * 1024];
                            var budget = System.Diagnostics.Stopwatch.StartNew();
                            int count;
                            while ((count = input.Read(buffer)) != 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (PostSuccessArtifactCleanup.CleanupShouldYield(appRoot)) return;
                                if (budget.Elapsed > TimeSpan.FromSeconds(2)) throw new IOException("Large publish file retained without automatic cleanup authority.");
                                hash.AppendData(buffer, 0, count);
                            }
                            inventory.Add("F:" + entry.RelativePath, Convert.ToHexString(hash.GetHashAndReset()));
                        }
                    }
                    await Task.Delay(1, ct);
                }
                using (var operation = PostSuccessArtifactCleanup.TryAcquireCleanupLease(appRoot))
                {
                    if (operation is null) return;
                    using var target = ApplicationBackupRetention.AcquireTargetLease(request.Proof);
                    if (target is null) return;
                    RequireScope(appRoot, request);
                    // This proof contains only the entries observed while copying
                    // publish output; runtime additions can never enter it.
                    var proof = request.Proof with { Inventory = inventory };
                    Directory.CreateDirectory(Path.GetDirectoryName(request.Destination)!);
                    var pending = request.Destination + "." + Guid.NewGuid().ToString("N") + ".pending";
                    RecoveryPointContract.WriteComplete(pending, proof);
                    File.Move(pending, request.Destination, overwrite: true);
                }
                receipt.Dispose();
                File.Delete(path);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report("[BACKUP RETENTION] Publish proof unavailable; backups retained: " + SecretRedactor.Redact(ex.Message));
                // A refused proof must not hold disposable staging forever.
                // Keep its request as evidence; it grants no backup deletion.
                try { File.Move(path, path + ".abandoned", overwrite: true); }
                catch (Exception archiveError) { report("[BACKUP RETENTION] Proof request retained: " + SecretRedactor.Redact(archiveError.Message)); }
            }
        }
    }
}
