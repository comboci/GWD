using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Data-only mapping; recognizing a CLR does not authorize activation.
public sealed record IisHostingContract(TechnologyBuildStrategy Strategy,string ManagedRuntimeVersion,
    string ManagedPipelineMode,bool Enable32Bit,string[] RequiredFeatures,bool ActivationQualified)
{
    public static IisHostingContract For(TechnologyBuildStrategy strategy) => strategy switch
    {
        TechnologyBuildStrategy.DotNetPublish or TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild
            =>new(strategy,"","Integrated",false,["IIS-StaticContent","IIS-DefaultDocument"],true),
        TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler
            =>new(strategy,"v4.0","Integrated",false,["IIS-StaticContent","IIS-DefaultDocument","IIS-ASPNET45",
                "IIS-NetFxExtensibility45","IIS-ISAPIExtensions","IIS-ISAPIFilter"],false),
        _=>throw new InvalidOperationException("No reviewed IIS runtime contract for this technology.")
    };

    public static void ValidateNewIdentity(string site,string pool,int port,string host)
    {
        bool validName(string value)=>!string.IsNullOrWhiteSpace(value)&&value==value.Trim()&&
            Regex.IsMatch(value,@"\A[A-Za-z0-9][A-Za-z0-9 ._-]{0,99}\z",RegexOptions.CultureInvariant)&&!value.EndsWith('.');
        if(!validName(site)||!validName(pool)||port is <1 or >65535||
            new[]{"Default Web Site","DefaultAppPool","Classic .NET AppPool",".NET v4.5",".NET v4.5 Classic"}.Any(
                name=>name.Equals(site,StringComparison.OrdinalIgnoreCase)||name.Equals(pool,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("New dedicated IIS site/pool requires valid non-default identities and HTTP port.");
        if(host.Length>253||host.Length>0&&(!Regex.IsMatch(host,@"\A[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?\z",RegexOptions.CultureInvariant)||
            host.Split('.').Any(x=>x.Length is <1 or >63||x.StartsWith('-')||x.EndsWith('-'))))
            throw new InvalidOperationException("New IIS binding requires an empty or literal DNS Host Header.");
    }

    public static void RequireUnoccupied(string site,string pool,int port,IEnumerable<IisSiteInfo> sites,IEnumerable<IisAppPoolInfo> pools)
    {
        var existing=sites.ToArray();
        if(existing.Any(x=>x.Name.Equals(site,StringComparison.OrdinalIgnoreCase))||
            pools.Any(x=>x.Name.Equals(pool,StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Both site and app pool names must be absent; no existing object is adopted or changed.");
        if(IisPortSafety.ParseBindings(existing).Any(x=>x.Port==port))
            throw new IOException("New IIS provisioning requires an unused HTTP port; no binding is taken over.");
    }
}
