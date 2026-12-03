using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Software-wide policy. Profile fields are operation snapshots for the existing
// engine, not independently persisted or editable project preferences.
public sealed record BuildCleanupPolicy(
    string LocalBuildConfiguration = "Release",
    bool AutomaticallyCleanOldTestArtifacts = false,
    int TestArtifactRetentionDays = 7,
    bool BackgroundCleanupAfterSuccess = false,
    bool CreateBackupBeforeDeployment = false,
    int ApplicationBackupRetentionDays = 7,
    bool AutomaticallyCleanExpiredApplicationBackups = false,
    int PreviousDeploymentRetentionCount = 1,
    bool CleanupPreviousDeployments = false)
{
    internal static readonly HashSet<string> ProfileFields = new(StringComparer.Ordinal)
    {
        nameof(DeploymentProfile.LocalBuildConfiguration),
        nameof(DeploymentProfile.AutomaticallyCleanOldTestArtifacts),
        nameof(DeploymentProfile.TestArtifactRetentionDays),
        nameof(DeploymentProfile.BackgroundCleanupAfterSuccess),
        nameof(DeploymentProfile.CreateBackupBeforeDeployment),
        nameof(DeploymentProfile.ApplicationBackupRetentionDays),
        nameof(DeploymentProfile.AutomaticallyCleanExpiredApplicationBackups),
        nameof(DeploymentProfile.KeepPreviousDeploymentForRollback),
        nameof(DeploymentProfile.PreviousDeploymentRetentionCount),
        nameof(DeploymentProfile.CleanupPreviousDeployments)
    };

    internal void Validate()
    {
        if (LocalBuildConfiguration is not ("Debug" or "Release") ||
            TestArtifactRetentionDays is not (2 or 3 or 7) ||
            ApplicationBackupRetentionDays is < 7 or > 3650 ||
            PreviousDeploymentRetentionCount is < 1 or > 20)
            throw new IOException("Invalid software-wide Build, Backup & Cleanup settings.");
    }

    internal void ApplyTo(DeploymentProfile profile, bool keepPrevious)
    {
        Validate();
        profile.LocalBuildConfiguration = LocalBuildConfiguration;
        profile.AutomaticallyCleanOldTestArtifacts = AutomaticallyCleanOldTestArtifacts;
        profile.TestArtifactRetentionDays = TestArtifactRetentionDays;
        profile.BackgroundCleanupAfterSuccess = BackgroundCleanupAfterSuccess;
        profile.CreateBackupBeforeDeployment = CreateBackupBeforeDeployment;
        profile.ApplicationBackupRetentionDays = ApplicationBackupRetentionDays;
        profile.AutomaticallyCleanExpiredApplicationBackups = AutomaticallyCleanExpiredApplicationBackups;
        profile.KeepPreviousDeploymentForRollback = keepPrevious;
        profile.PreviousDeploymentRetentionCount = PreviousDeploymentRetentionCount;
        profile.CleanupPreviousDeployments = CleanupPreviousDeployments;
    }
}
