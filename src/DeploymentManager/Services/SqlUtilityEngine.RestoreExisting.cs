using System.Data;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

internal static partial class SqlUtilityEngine
{
    internal sealed class ExistingRestorePlan : IDisposable
    {
        internal readonly LifecycleTarget Target;
        internal readonly PreparedMedia Input;
        internal readonly BackupMedia Media;
        internal readonly RestoreFile[] Files;
        internal ExistingRestorePlan(LifecycleTarget target, PreparedMedia input, BackupMedia media, RestoreFile[] files)
        { Target = target; Input = input; Media = media; Files = files; }

        internal string Description => Target.Description + "\r\n\r\nSource database: " + Media.Database +
            "\r\nSource server: " + Media.SourceServer + "\r\nBackup completed: " + Media.Finished.ToString("yyyy-MM-dd HH:mm:ss") +
            "\r\nBackup set: " + Media.BackupSetId + "\r\nSHA-256: " + Input.Digest + "\r\n\r\nREPLACE existing data/log files:\r\n" +
            string.Join("\r\n", Files.Select(f => f.Source.LogicalName + " → " + f.Destination)) +
            "\r\n\r\nThis overwrites current database contents with the selected full backup. A new verified full safety BAK is mandatory. " +
            "No tail-log or point-in-time recovery is performed. Keep external applications/clients stopped throughout.";
        public void Dispose() => Input.Dispose();
    }

    private static RestoreFile[] ExistingLayout(LifecycleTarget target, BackupMedia media)
    {
        var destinations = SqlUtilityRestoreLayout.Match(target.Selected.Name, target.Stamp.FamilyGuid,
            media.Database, media.FamilyGuid,
            media.Files.Select(f => new SqlUtilityRestoreLayout.MediaFile(f.Id, f.LogicalName, f.Kind, f.Bytes)).ToArray(),
            target.Files.Select(f => new SqlUtilityRestoreLayout.CurrentFile(f.Id, f.Logical, f.Kind, f.Path, f.Bytes)).ToArray());
        return media.Files.Select((f, index) => new RestoreFile(f, destinations[index].Path)).ToArray();
    }

    private static async Task RequireExistingRestorePathsAsync(SqlConnection connection, ExistingRestorePlan plan, CancellationToken ct)
    {
        if (!ExistingLayout(plan.Target, plan.Media).SequenceEqual(plan.Files))
            throw new IOException("Approved restore layout is inconsistent.");
        var target = plan.Target;
        foreach (var file in plan.Files)
        {
            var path = RequireSqlFilePath(file.Destination);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Restore target is not an ordinary local SQL file.");
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(path, plan.Input.Path);
        }
        await RequireUnregisteredPathsAsync(connection, plan.Files.Select(f => f.Destination), ct, target.Stamp.Id);
        // Existing files are reused; check at least the additional allocated
        // space plus a reserve on each literal destination volume.
        foreach (var group in plan.Files.GroupBy(f => Path.GetPathRoot(f.Destination)!, StringComparer.OrdinalIgnoreCase))
        {
            var additional = group.Sum(f => Math.Max(0, f.Source.Bytes - target.Files.Single(x => x.Id == f.Source.Id).Bytes));
            if (new DriveInfo(group.Key).AvailableFreeSpace < checked(additional + 256L * 1024 * 1024))
                throw new IOException("Insufficient free space on a destination volume: " + group.Key);
        }
    }

    internal static async Task<ExistingRestorePlan> PrepareExistingRestoreAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        SqlUtilityDatabase selected, string input, string extractionDirectory, IProgress<string> progress, CancellationToken ct)
    {
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        var target = await ReadLifecycleTargetAsync(connection, selected, "MULTI_USER", ct);
        await RequireNoUserSessionsAsync(connection, target.Stamp.Id, ct);
        progress.Report("Inspecting and verifying the selected full backup.");
        var prepared = await PrepareMediaAsync(input, extractionDirectory, ct);
        try
        {
            var media = await ReadMediaAsync(connection, prepared.Path, ct);
            RequireManifestMatches(prepared, media);
            var plan = new ExistingRestorePlan(target, prepared, media, ExistingLayout(target, media));
            await RequireExistingRestorePathsAsync(connection, plan, ct);
            await VerifyMediaAsync(connection, prepared.Path, [], ct);
            await RequireTargetAsync(connection, target, "MULTI_USER", ct);
            return plan;
        }
        catch (Exception ex)
        {
            prepared.Dispose();
            if (prepared.CleanupWarning is not null) throw new IOException(prepared.CleanupWarning, ex);
            throw;
        }
    }

    private static async Task RecheckExistingMediaAsync(SqlConnection connection, ExistingRestorePlan plan, CancellationToken ct)
    {
        var actual = await ReadMediaAsync(connection, plan.Input.Path, ct);
        RequireManifestMatches(plan.Input, actual);
        if (actual.Database != plan.Media.Database || actual.SourceServer != plan.Media.SourceServer ||
            actual.BindingId != plan.Media.BindingId || actual.FamilyGuid != plan.Media.FamilyGuid ||
            actual.BackupSetId != plan.Media.BackupSetId || actual.Finished != plan.Media.Finished ||
            actual.CopyOnly != plan.Media.CopyOnly || !actual.Files.SequenceEqual(plan.Media.Files) ||
            await MediaHashAsync(plan.Input.Guard, ct) != plan.Input.Digest)
            throw new IOException("Approved restore media changed.");
        await RequireExistingRestorePathsAsync(connection, plan, ct);
    }

    internal static async Task<LifecycleReceipt> RestoreExistingAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        ExistingRestorePlan plan, string safetyPath, IProgress<string> progress, CancellationToken ct)
    {
        var target = plan.Target;
        // Never reuse the source archive/media as a safety backup.
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(RequireNewMediaPath(safetyPath), plan.Input.Path);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        await RequireTargetAsync(connection, target, "MULTI_USER", ct);
        await RequireNoUserSessionsAsync(connection, target.Stamp.Id, ct);
        await RecheckExistingMediaAsync(connection, plan, ct);
        using var safety = await CreateLifecycleSafetyAsync(spec, server, target, safetyPath, progress, ct);
        await RecheckExistingMediaAsync(connection, plan, ct);
        await VerifyMediaAsync(connection, plan.Input.Path, [], ct);
        ct.ThrowIfCancellationRequested();
        bool accessAttempted = false, restoreAttempted = false;
        try
        {
            await EnterSingleUserAsync(connection, target, () => accessAttempted = true);
            await RequireExistingRestorePathsAsync(connection, plan, CancellationToken.None);
            progress.Report("Restoring approved full backup over the exact existing database. Safety BAK retained.");
            await using (var command = MediaCommand(connection, IdentityGuard(target) + "RESTORE DATABASE " +
                QuoteIdentifier(target.Selected.Name) +
                " FROM DISK=@media WITH FILE=1, CHECKSUM, STOP_ON_ERROR, RECOVERY, REPLACE, STATS=5" +
                MoveOptions(plan.Files) + ";", plan.Input.Path))
            {
                restoreAttempted = true;
                await ExecuteWithProgressAsync(connection, command, progress, CancellationToken.None);
            }
            await using var verified = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            await VerifyRegisteredAsync(verified, target.Selected.Name, target.Files, target.Stamp.FamilyGuid, CancellationToken.None);
            var stamp = await CatalogAsync(verified, target.Selected.Name, CancellationToken.None)
                ?? throw new IOException("Restored database disappeared.");
            await ReturnToMultiUserAsync(verified, target.Selected.Name, stamp, CancellationToken.None);
            await RequireOrdinaryDatabaseAsync(verified, stamp, "MULTI_USER", CancellationToken.None);
            await VerifyRegisteredAsync(verified, target.Selected.Name, target.Files, target.Stamp.FamilyGuid, CancellationToken.None);
            return new("Existing database restored and verified ONLINE with approved file paths and family identity.", safety.Receipt.Path);
        }
        catch (Exception ex)
        {
            plan.Input.RetainForReview();
            // After a native restore begins, the catalog/data may be partially
            // restored. Never try to repair or retry automatically.
            var recovery = restoreAttempted ? "Native RESTORE was attempted; manual catalog/media review required."
                : accessAttempted ? await RecoverAccessAsync(spec, server, target) : "No access-mode mutation attempted.";
            throw new IOException("Existing restore did not verify. Safety backup retained: " + safety.Receipt.Path +
                ". " + recovery + " No automatic rollback or DROP performed. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }
}
