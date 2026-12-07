using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Models;

// Evidence about one managed startup assembly, not all source, payload or
// the running process. A reported commit is never a clean-checkout proof.
public sealed record ArtifactReleaseEvidence(string AssemblyVersion, string ModuleVersionId,
    string AssemblySha256, string? ReportedSourceRevision, string? DeclaredSourceVersion,
    string DiskVerification)
{
    internal static string? Revision(string? value)
    {
        if (value is null || value.Length > 256) return null;
        var normalized = value.Trim().ToLowerInvariant();
        return normalized is not null &&
            Regex.IsMatch(normalized, @"\A(?=[0-9a-f]*[1-9a-f])(?:[0-9a-f]{40}|[0-9a-f]{64})\z")
            ? normalized : null;
    }

    internal static ArtifactReleaseEvidence? Normalize(ArtifactReleaseEvidence? value)
    {
        var hash = value?.AssemblySha256;
        if (value is null || value.AssemblyVersion is not { Length: > 0 and <= 64 } ||
            !Version.TryParse(value.AssemblyVersion, out var assembly) ||
            assembly.Build < 0 || assembly.Revision < 0 ||
            !Guid.TryParseExact(value.ModuleVersionId, "D", out var mvid) || mvid == Guid.Empty ||
            hash is null || hash.Length != 64 || !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z") ||
            value.DiskVerification is not ("PUBLISHED_ONLY" or "HOSTED_MATCH" or "HOSTED_MISMATCH" or "HOSTED_NOT_VERIFIED"))
            return null;
        var declared = value.DeclaredSourceVersion;
        // Only a bounded numeric declaration is kept in this structured
        // identity object. Arbitrary product labels stay in existing metadata.
        if (declared is not { Length: > 0 and <= 64 } ||
            !Regex.IsMatch(declared, @"\A[0-9]+(?:\.[0-9]+){1,3}\z") || !Version.TryParse(declared, out _))
            declared = null;
        return new(assembly.ToString(), mvid.ToString("D"), hash.ToLowerInvariant(),
            Revision(value.ReportedSourceRevision), declared, value.DiskVerification);
    }

    internal string VersionForHistory()
    {
        // The declared product version may have three components while the
        // assembly always has four. Use it only when the numbers agree.
        if (Version.TryParse(DeclaredSourceVersion, out var declared) &&
            new Version(declared.Major, declared.Minor, Math.Max(0, declared.Build), Math.Max(0, declared.Revision)).ToString() == AssemblyVersion)
            return DeclaredSourceVersion!;
        return AssemblyVersion;
    }
}
