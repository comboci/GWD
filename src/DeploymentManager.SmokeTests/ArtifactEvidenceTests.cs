using System.Reflection;
using System.Security.Cryptography;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

[assembly: AssemblyMetadata("GwdReportedSourceRevision", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class ArtifactEvidenceTests
{
    internal static void Run(string root)
    {
        var product = typeof(DeploymentService).Assembly;
        var reader = product.GetType("GenericWeb.DeploymentManager.Services.PublishedAssemblyEvidenceReader")!
            .GetMethod("ReadManagedAssembly", BindingFlags.Static | BindingFlags.NonPublic)!;
        var own = typeof(ArtifactEvidenceTests).Assembly;
        var evidence = (ArtifactReleaseEvidence?)reader.Invoke(null, new object?[] { own.Location, null, own.GetName().Name });
        if (evidence is null || evidence.ReportedSourceRevision != new string('a', 40) ||
            evidence.ModuleVersionId != own.ManifestModule.ModuleVersionId.ToString("D") ||
            evidence.AssemblyVersion != own.GetName().Version!.ToString() ||
            evidence.AssemblySha256 != Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(own.Location))).ToLowerInvariant() ||
            evidence.DiskVerification != "PUBLISHED_ONLY")
            throw new InvalidOperationException("Managed metadata and exact file hash evidence mismatch.");
        if (reader.Invoke(null, new object?[] { own.Location, null, "AnotherAssembly" }) is not null)
            throw new InvalidOperationException("An arbitrary DLL cannot substitute for the selected startup entry.");
        var policy = product.GetType("GenericWeb.DeploymentManager.Services.NativePublishCachePolicy")!
            .GetMethod("IsExplicitOptIn", BindingFlags.Static | BindingFlags.NonPublic)!;
        var file = Path.Combine(root, "native-cache-opt-in.csproj");
        const string literal = "<GwdNativeStaticWebAssetsIncremental>true</GwdNativeStaticWebAssetsIncremental>";
        bool OptIn(string xml)
        {
            File.WriteAllText(file, xml);
            return (bool)policy.Invoke(null, new object[] { file })!;
        }
        if (!OptIn("<Project><PropertyGroup>" + literal + "</PropertyGroup></Project>") ||
            OptIn("<Project><PropertyGroup>" + literal + literal + "</PropertyGroup></Project>") ||
            OptIn("<Project><PropertyGroup>" + literal + literal.ToLowerInvariant() + "</PropertyGroup></Project>") ||
            OptIn("<Project><PropertyGroup Condition=\"'x'=='x'\">" + literal + "</PropertyGroup></Project>") ||
            OptIn("<Project><PropertyGroup>" + literal.Replace("true", "$(Unknown)") + "</PropertyGroup></Project>") ||
            OptIn("<Project><Target Name=\"Other\"><PropertyGroup>" + literal + "</PropertyGroup></Target></Project>") ||
            OptIn("<Project/>"))
            throw new InvalidOperationException("Native static asset cache admission accepted ambiguous or absent contract.");
        var environmentPolicy = policy.DeclaringType!.GetMethod("IsLocalIncrementalEnvironment", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Local(string? ci, string? sdkCi) => (bool)environmentPolicy.Invoke(null, new object?[] { ci, sdkCi })!;
        if (!Local(null, null) || !Local("0", "false") || Local("true", null) ||
            Local(null, "true") || Local("yes", null) || Local(null, "unrecognized"))
            throw new InvalidOperationException("Native cache admission must retain conservative CI behavior.");
        var noRevision = (ArtifactReleaseEvidence?)reader.Invoke(null, new object?[] { product.Location, null, product.GetName().Name });
        if (noRevision is null || noRevision.ReportedSourceRevision is not null)
            throw new InvalidOperationException("A missing product-reported revision must stay unknown.");
        var normalize = typeof(ArtifactReleaseEvidence).GetMethod("Normalize", BindingFlags.Static | BindingFlags.NonPublic)!;
        var invalid = evidence with { ReportedSourceRevision = new string('0', 40) };
        if (((ArtifactReleaseEvidence)normalize.Invoke(null, new object[] { invalid })!).ReportedSourceRevision is not null ||
            normalize.Invoke(null, new object[] { evidence with { AssemblySha256 = "not-a-hash" } }) is not null)
            throw new InvalidOperationException("Invalid artifact identity metadata accepted.");
        Console.WriteLine("PASS: actual PE metadata, reported revision, file SHA256, invalid evidence and literal cache admission fixtures.");
    }
}
