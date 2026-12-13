using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

internal static class PublishedAssemblyEvidenceReader
{
    internal static ArtifactReleaseEvidence? ReadPublished(string folder, string? sourceVersion)
    {
        // Inspect only the declared hosting entry, never an arbitrary DLL.
        var application = PublishedWebApplication.Inspect(folder, inspectTree: false);
        var stem = Path.GetFileNameWithoutExtension(application.ApplicationBinary);
        var managed = DeploymentPathSafety.RelativeFile(folder, stem + ".dll");
        if (!SourceMetadata.OptionalFile(managed)) return null; // e.g. unsupported single-file apphost
        return ReadManagedAssembly(managed, sourceVersion, stem);
    }

    internal static ArtifactReleaseEvidence? ReadManagedAssembly(string file, string? sourceVersion, string? expectedName = null)
    {
        if (!SourceMetadata.OptionalFile(file)) return null;
        // Same handle for both metadata and hash; disallow concurrent writes.
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 512L * 1024 * 1024) return null;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) return null;
        var md = pe.GetMetadataReader();
        if (!md.IsAssembly) return null;
        var definition = md.GetAssemblyDefinition();
        if (expectedName is not null && !string.Equals(md.GetString(definition.Name), expectedName, StringComparison.OrdinalIgnoreCase))
            return null;
        var module = md.GetModuleDefinition();
        var revisions = new List<string?>();
        foreach (var handle in definition.GetCustomAttributes())
        {
            var attribute = md.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference || md.GetString(constructor.Name) != ".ctor") continue;
            var type = md.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (md.GetString(type.Namespace) != "System.Reflection" || md.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
            var value = md.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1) throw new BadImageFormatException("Invalid assembly metadata attribute.");
            var key = value.ReadSerializedString();
            if (key != "GwdReportedSourceRevision") continue;
            var revision = value.ReadSerializedString();
            revisions.Add(value.ReadUInt16() == 0 && value.RemainingBytes == 0 ? ArtifactReleaseEvidence.Revision(revision) : null);
        }
        var reported = revisions.Count == 1 ? revisions[0] : null;
        stream.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return ArtifactReleaseEvidence.Normalize(new(definition.Version.ToString(), md.GetGuid(module.Mvid).ToString("D"),
            hash, reported, sourceVersion, "PUBLISHED_ONLY"));
    }
}

public sealed partial class DeploymentService
{
    private void CapturePublishedAssemblyEvidence(BuildPerformanceTrace trace, string output, DeploymentProfile? compiled)
    {
        // Observations are attempt-local. An unsupported/unreadable assembly
        // must never inherit an identity from another deployment.
        trace.ArtifactEvidence = null;
        var declared = compiled is null ? null : TryReadSourceVersion(compiled);
        var evidence = TryObserveAssembly(output, declared);
        if (evidence is null)
        {
            ReportArtifactObservation("[ARTIFACT] Managed startup identity UNAVAILABLE; no source or live identity inferred.");
            return;
        }
        trace.ArtifactEvidence = evidence;
        _runner.CodeQuality?.BindArtifactEvidence(evidence);
        ReportArtifactObservation($"[ARTIFACT] assembly_version={evidence.AssemblyVersion}; mvid={evidence.ModuleVersionId}; assembly_sha256={evidence.AssemblySha256}; reported_revision={evidence.ReportedSourceRevision ?? "UNAVAILABLE"}; revision_evidence={(evidence.ReportedSourceRevision is null ? "UNAVAILABLE" : "ARTIFACT_REPORTED_UNVERIFIED")}; disk=PUBLISHED_ONLY. Not full-source or live-process verification.");
    }

    private void ReportArtifactObservation(string message)
    {
        try { _runner.Report(message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            try { InternalDiagnostics.Record(ex, "Report managed artifact observation"); } catch { }
        }
    }

    private static ArtifactReleaseEvidence? TryObserveAssembly(string output, string? declared)
    {
        try { return PublishedAssemblyEvidenceReader.ReadPublished(output, declared); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { InternalDiagnostics.Record(ex, "Observe managed startup assembly"); } catch { }
            return null;
        }
    }

    private void VerifyHostedAssemblyEvidence(string target)
    {
        var trace = LastPerformanceSnapshot;
        var expected = trace?.ArtifactEvidence;
        if (trace is null || expected is null) return;
        var actual = TryObserveAssembly(target, expected.DeclaredSourceVersion);
        var status = actual is null ? "HOSTED_NOT_VERIFIED" :
            actual.AssemblySha256 == expected.AssemblySha256 && actual.ModuleVersionId == expected.ModuleVersionId
                ? "HOSTED_MATCH" : "HOSTED_MISMATCH";
        var evidence = expected with { DiskVerification = status };
        trace.ArtifactEvidence = evidence;
        _runner.CodeQuality?.BindArtifactEvidence(evidence);
        ReportArtifactObservation("[ARTIFACT] disk=" + status + "; staged/hosted managed startup assembly comparison only. Live process identity requires its separate configured verification.");
        if (status == "HOSTED_MISMATCH")
            throw new IOException("Hosted startup assembly differs from the observed published assembly.");
        // Existing runtime/transfer policies still govern an unavailable
        // optional diagnostic observation. Never report it as verified.
    }
}
