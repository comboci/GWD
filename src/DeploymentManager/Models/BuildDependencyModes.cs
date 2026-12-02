namespace GenericWeb.DeploymentManager.Models;

// Persist independent defaults. Prepared publish never consumes package restore.
public sealed record BuildDependencyModes(string FastLocalTest = "Hybrid", string FastIisUpdate = "Offline Only",
    string FullIisDeploy = "Hybrid", string VisualStudioPrepared = "Hybrid")
{
    public static readonly string[] Choices=["Offline Only","Hybrid","Online","Neutral"];
    // Neutral leaves package-source and cache selection to the project's normal tools.
    private static string Valid(string? value, string fallback)
    {
        if (string.Equals(value, "Neutral", StringComparison.OrdinalIgnoreCase)) return "Neutral";
        if (string.Equals(value, "Offline Only", StringComparison.OrdinalIgnoreCase)) return "Offline Only";
        if (string.Equals(value, "Hybrid", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "Local First", StringComparison.OrdinalIgnoreCase)) return "Hybrid";
        if (string.Equals(value, "Online", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "Online / Normal", StringComparison.OrdinalIgnoreCase)) return "Online";
        return fallback;
    }

    public BuildDependencyModes Normalized() => new(Valid(FastLocalTest, "Hybrid"), Valid(FastIisUpdate, "Offline Only"),
        Valid(FullIisDeploy, "Hybrid"), Valid(VisualStudioPrepared, "Hybrid"));

    // Preserve a previously explicit ordinary preference when upgrading V298.
    public static BuildDependencyModes FromLegacy(string? ordinary) =>
        new(Valid(ordinary, "Hybrid"), "Offline Only", Valid(ordinary, "Hybrid"), Valid(ordinary, "Hybrid"));

    public string ForBuild(string? mode) => mode switch
    {
        "Fast IIS Update" => FastIisUpdate,
        "Full IIS Deploy" => FullIisDeploy,
        "Visual Studio prepared" => VisualStudioPrepared,
        "Prepared IIS Publish" => "Hybrid", // Inert value; restore is bypassed.
        _ => FastLocalTest
    };
}
