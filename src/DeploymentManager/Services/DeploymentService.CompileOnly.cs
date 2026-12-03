using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Keep the existing GUI Compile Only entrypoint and its selected policy.
    // The shared standard engine owns the sole invocation, not the deploy pipeline.
    internal async Task CompileSelectedDotNetOnlyAsync(DeploymentProfile selected, CancellationToken ct)
    {
        if (selected.BuildMode != "Fast Local Test")
            throw new InvalidOperationException("Compile Only mode is required.");
        await CompileStandardDotNetAsync(selected,
            new StandardDotNetOptions(NormalizeDependencyMode(selected.DependencyResolutionMode)), ct);
    }
}
