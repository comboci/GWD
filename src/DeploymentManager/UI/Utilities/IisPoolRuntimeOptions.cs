namespace GenericWeb.DeploymentManager.UI.Utilities;

internal static class IisPoolRuntimeOptions
{
    private const string Unmanaged = "No Managed Code";
    private const string Clr4 = "CLR v4.0";
    internal static readonly string[] Supported = [Unmanaged, Clr4];

    internal static string Display(string? value) => value switch
    {
        null => "Unknown",
        "" => Unmanaged,
        "v4.0" => Clr4,
        "v2.0" => "CLR v2.0",
        _ => $"Other ({value})"
    };

    internal static string[] ForExisting(string current) => current is "" or "v4.0"
        ? Supported : [Display(current), .. Supported];

    internal static string ProposedValue(string choice) => choice switch
    {
        Unmanaged => "",
        Clr4 => "v4.0",
        _ => throw new ArgumentException("Choose a supported managed runtime.")
    };
}
