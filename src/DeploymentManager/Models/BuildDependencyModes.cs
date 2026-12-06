namespace GenericWeb.DeploymentManager.Models;

// Persist independent defaults. Prepared publish never consumes package restore.
public sealed record BuildDependencyModes(string FastLocalTest = "Neutral", string FastIisUpdate = "Offline Only",
    string FullIisDeploy = "Hybrid", string VisualStudioPrepared = "Hybrid", string DirectIisPublish = "Neutral")
{
    public static readonly string[] Choices=["Offline Only","Hybrid","Online","Neutral"];

    // Preserve the existing stored/CLI mode identifier; the GUI uses the owner-facing name.
    public static string DisplayMode(string? mode) => mode switch
    {
        "Fast Local Test" => "Compile Only",
        "Visual Studio prepared" => "Select a supported mode",
        null or "" => "Not selected",
        _ => mode
    };

    public static bool IsSelectableMode(string? mode) =>
        mode is "Fast Local Test" or "Direct IIS Publish" or "Fast IIS Update" or "Full IIS Deploy" or "Prepared IIS Publish";
    public static bool IsSimpleIisMode(string? mode) => mode is "Direct IIS Publish" or "Fast IIS Update" or "Prepared IIS Publish";
    // Neutral leaves package-source and cache selection to the project's normal tools.
    private static string Valid(string? value, string fallback)
    {
        if (string.Equals(value, "Neutral", StringComparison.OrdinalIgnoreCase)) return "Neutral";
        if (string.Equals(value, "Offline Only", StringComparison.OrdinalIgnoreCase)) return "Offline Only";
        if (string.Equals(value, "Hybrid", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "Local First", StringComparison.OrdinalIgnoreCase)) return "Hybrid";
        if (string.Equals(value, "Online", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "Online / Normal", StringComparison.OrdinalIgnoreCase)) return "Online";
        return fallback;
    }

    public BuildDependencyModes Normalized() => new(Valid(FastLocalTest, "Neutral"), Valid(FastIisUpdate, "Offline Only"),
        Valid(FullIisDeploy, "Hybrid"), Valid(VisualStudioPrepared, "Hybrid"), Valid(DirectIisPublish, "Neutral"));

    // Preserve a previously explicit ordinary preference when upgrading V298.
    public static BuildDependencyModes FromLegacy(string? ordinary) =>
        new(Valid(ordinary, "Hybrid"), "Offline Only", Valid(ordinary, "Hybrid"), Valid(ordinary, "Hybrid"));

    public string ForBuild(string? mode) => mode switch
    {
        "Direct IIS Publish" => DirectIisPublish,
        "Fast IIS Update" => FastIisUpdate,
        "Full IIS Deploy" => FullIisDeploy,
        "Visual Studio prepared" => VisualStudioPrepared,
        "Prepared IIS Publish" => "Hybrid", // Inert value; restore is bypassed.
        _ => FastLocalTest
    };
}
