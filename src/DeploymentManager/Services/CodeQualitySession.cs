using GenericWeb.DeploymentManager.CodeQuality;
using GenericWeb.DeploymentManager.Models;
using System.Text;

namespace GenericWeb.DeploymentManager.Services;

// All entry points are fail-open. Collection failure must never change process results.
public sealed class CodeQualitySession
{
    private DiagnosticCollector? _collector;
    public static DiagnosticStore Store(AppDataService appData) => new(Path.Combine(appData.Root, "CodeQuality"));
    public void Start(AppDataService appData, DeploymentProfile profile, string projectId, string attemptId)
    {
        try
        {
            // No directory enumeration or file hashing at attempt start.
            // Source evidence is supplied by the already mandatory verified
            // workspace inventory when it becomes available.
            _collector = new DiagnosticCollector(new BuildDiagnostics
            {
                ProjectId = projectId, AttemptId = attemptId, BuildMode = profile.BuildMode,
                SourceFingerprint = "Unavailable", CollectionStatus = "Collecting",
                EnvironmentFingerprint = DiagnosticParser.Hash($"{Environment.OSVersion}|{Environment.Version}|{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}|{profile.OfflineBuild}|{profile.DependencyResolutionMode}")
            }, Store(appData), SecretRedactor.Redact, initializeStore: false);
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Code Quality start (non-blocking)"); }
    }
    // Diagnostic-only evidence. Hash the existing names and SHA256 values,
    // never reopen source files. This is not a build-skip authorization.
    internal void BindVerifiedSourceFingerprint(IReadOnlyDictionary<string, string> inventory)
    {
        try
        {
            if (_collector is null || inventory.Count == 0) return;
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            foreach (var (path, sha) in inventory.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes(path.Replace('\\', '/') + "\n" + sha + "\n"));
            }
            _collector.SetSourceFingerprint("SHA256-InventoryV1:" + Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch (Exception ex) { Failed(ex); }
    }
    internal void BindArtifactEvidence(ArtifactReleaseEvidence evidence)
    {
        try
        {
            var verified = ArtifactReleaseEvidence.Normalize(evidence);
            if (verified is null) return;
            _collector?.SetArtifactEvidence(verified.ReportedSourceRevision, verified.AssemblyVersion,
                verified.ModuleVersionId, verified.AssemblySha256, verified.DiskVerification);
        }
        catch (Exception ex) { Failed(ex); }
    }

    public Stage? Begin(string tool, string arguments)
    {
        try { return _collector?.Begin(tool, arguments); }
        catch (Exception ex) { Failed(ex); return null; }
    }
    public void Line(Stage? stage, string stream, string line)
    {
        if (stage is null) return;
        try { _collector?.Line(stage, stream, line); } catch (Exception ex) { Failed(ex); }
    }
    public void End(Stage? stage, int? code, string status)
    {
        if (stage is null) return;
        try { _collector?.End(stage, code, status); } catch (Exception ex) { Failed(ex); }
    }
    public void Finish(string result)
    {
        try { _collector?.Finish(result); } catch (Exception ex) { Failed(ex); }
        finally { _collector = null; }
    }
    private void Failed(Exception ex)
    {
        if (_collector is not null) _collector.Build.CollectionStatus = "Partial";
        InternalDiagnostics.Record(ex, "Code Quality collection (non-blocking)");
    }
}
