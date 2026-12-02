namespace GenericWeb.DeploymentManager.Services;

public enum TechnologyBuildStrategy
{
    Unsupported, DotNetPublish, ClassicMsBuild, ClassicWebSiteCompiler, StaticCopy, NpmBrowserBuild
}

// This contract authorizes only package preparation; it cannot authorize IIS
// activation. No process or tool discovery runs while planning.
public sealed record TechnologyPackagePlan(TechnologyBuildStrategy Strategy, bool CanPrepare,
    string Detail, string EntryRelative, string ProjectRelative, string FrontendRelative,
    string FrontendOutput, bool RequiresNode, int FrameworkMajor)
{
    public bool IsBrowser => Strategy is TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild;
    public bool IsClassic => Strategy is TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler;
    // The existing ASP.NET Core deployment engine remains authoritative.
    // Classic packages can be built through Fast Local Test, not activated.
    public bool SupportsStandardWorkflow(string mode) => CanPrepare &&
        (IsBrowser && (mode is "Fast Local Test" or "Full IIS Deploy" or "Fast IIS Update") ||
         IsClassic && mode == "Fast Local Test");

    internal static TechnologyPackagePlan Inspect(SourceDiscoveryResult source)
    {
        TechnologyPackagePlan Block(string detail) => new(TechnologyBuildStrategy.Unsupported,false,detail,"","","","",false,0);
        string Relative(string path)
        {
            var root=DeploymentPathSafety.Normalize(source.Root);
            var full=DeploymentPathSafety.Normalize(path);
            if(!DeploymentPathSafety.Contains(root,full))throw new InvalidDataException("Build input escapes the selected source.");
            return Path.GetRelativePath(root,full);
        }
        try
        {
            var technology=source.Technology;
            if(technology.Projects.Any(x=>x.RequiredReferenceProblems>0))return Block("Required project reference missing or outside source.");
            if(technology.EntryRoot is null)return Block("No unique application root established.");
            var entry=Relative(technology.EntryRoot);
            var project=source.StartupProject is null?"":Relative(source.StartupProject);
            var front=source.FrontendRoot is null?"":Relative(source.FrontendRoot);
            var strategy=technology.Kind switch
            {
                WebTechnologyKind.AspNetCore when source.Ready && source.StartupProject is not null=>TechnologyBuildStrategy.DotNetPublish,
                WebTechnologyKind.AspNetFramework when source.StartupProject is not null &&
                    technology.Frameworks.Any(x=>x.StartsWith("v4.",StringComparison.OrdinalIgnoreCase)||
                        System.Text.RegularExpressions.Regex.IsMatch(x,@"\Anet4[0-9]{1,2}\z",System.Text.RegularExpressions.RegexOptions.IgnoreCase))=>TechnologyBuildStrategy.ClassicMsBuild,
                WebTechnologyKind.AspNetWebsite=>TechnologyBuildStrategy.ClassicWebSiteCompiler,
                WebTechnologyKind.StaticWeb=>TechnologyBuildStrategy.StaticCopy,
                WebTechnologyKind.JavaScriptFrontend=>TechnologyBuildStrategy.NpmBrowserBuild,
                _=>TechnologyBuildStrategy.Unsupported
            };
            if(strategy==TechnologyBuildStrategy.Unsupported)return Block("No qualified package builder for this technology in this release.");
            var node=strategy==TechnologyBuildStrategy.NpmBrowserBuild||(strategy==TechnologyBuildStrategy.DotNetPublish&&source.RequiresNode);
            // Classic project manifests that include JS build integration must
            // not be treated as plain MSBuild web applications.
            if(strategy==TechnologyBuildStrategy.ClassicMsBuild&&source.StartupProject is not null)
            {
                var info=new FileInfo(source.StartupProject);
                if(info.Length>2*1024*1024)return Block("Classic project metadata is oversized.");
                var projectText=File.ReadAllText(info.FullName);
                if(new[]{"npm ","pnpm ","yarn ","ClientApp","package.json"}.Any(x=>projectText.Contains(x,StringComparison.OrdinalIgnoreCase)))
                    return Block("Classic project has frontend build integration; a reviewed combined build contract is required.");
            }
            if(strategy==TechnologyBuildStrategy.ClassicWebSiteCompiler)
            {
                var bin=Path.Combine(technology.EntryRoot,"bin");
                if(Directory.Exists(bin)&&Directory.EnumerateFileSystemEntries(bin).Any())
                    return Block("Classic Web Site requires preexisting bin dependencies; explicit dependency staging is not yet implemented.");
            }
            string output="";
            if(node)
            {
                if(source.FrontendRoot is null)return Block("No associated frontend root established.");
                if(technology.FrontendTechnologies.Any(x=>x is "Node.js server" or "Next.js" or "Nuxt" or "SvelteKit"))
                    return Block("Node/SSR indicators require a separate reviewed server runtime contract.");
                if(technology.PackageManagers.Any(x=>x!="npm"))return Block("Only npm locked builds are implemented; other package managers are detected but not executed.");
                var npmRoot=source.FrontendRoot;
                if(!File.Exists(Path.Combine(npmRoot,"package-lock.json"))&&!File.Exists(Path.Combine(npmRoot,"npm-shrinkwrap.json")))
                    return Block("An npm lockfile is required for a repeatable package build.");
                var declared=GenericSourceDiscovery.ReadFrontendOutputDeclaration(source.Root);
                if(declared is not null)
                {
                    var value=declared.Replace('\\','/');
                    if(Path.IsPathRooted(value)||value.Contains(':')||value.Split('/').Any(x=>x is "" or "." or "..")||
                        value.IndexOfAny(new[]{'*','?','"','$','%','@'})>=0)
                        return Block("frontend.output must be a literal relative generated directory under frontend.root.");
                    var full=DeploymentPathSafety.Normalize(Path.Combine(npmRoot,value));
                    if(!DeploymentPathSafety.Contains(npmRoot,full)||string.Equals(npmRoot,full,StringComparison.OrdinalIgnoreCase))
                        return Block("Declared frontend output escapes the frontend root.");
                    output=Path.GetRelativePath(npmRoot,full);
                }
            }
            var detail=strategy switch
            {
                TechnologyBuildStrategy.DotNetPublish=>"Release dotnet restore/publish"+(node?" plus locked npm browser build.":"."),
                TechnologyBuildStrategy.ClassicMsBuild=>"Visual Studio MSBuild restore and Web Publishing Pipeline file-system publish.",
                TechnologyBuildStrategy.ClassicWebSiteCompiler=>"ASP.NET Framework v4 precompilation with aspnet_compiler.",
                TechnologyBuildStrategy.StaticCopy=>"Copy and verify browser assets; no compiler or .NET runtime required.",
                _=>"Locked npm install and browser build; fresh output must be unambiguous."
            };
            return new(strategy,true,detail+" Package only; IIS activation is not authorized by this action.",
                entry,project,front,output,node,source.FrameworkMajor);
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {return Block("Package plan could not be established: "+ex.GetType().Name);}
    }
}
