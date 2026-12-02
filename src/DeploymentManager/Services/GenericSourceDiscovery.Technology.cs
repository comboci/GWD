using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public enum WebTechnologyKind
{
    Unknown, Ambiguous, AspNetCore, AspNetFramework, AspNetWebsite,
    BlazorWebAssembly, StaticWeb, JavaScriptFrontend, JavaScriptServer, PhpExcluded
}

// Relative project paths and literal framework/provider evidence only. No raw
// build commands, configuration secrets, executable evaluation or layer guesses.
public sealed record WebProjectEvidence(string Path,string Technology,string Language,
    string[] Frameworks,string[] ProjectReferences,int RequiredReferenceProblems,int UnresolvedReferenceCount);
public sealed record WebTechnologyEvidence(WebTechnologyKind Kind,string Name,string? EntryRoot,
    string[] Frameworks,WebProjectEvidence[] Projects,string[] FrontendTechnologies,string[] PackageManagers,string[] Findings)
{
    public static WebTechnologyEvidence Unknown { get; } =
        new(WebTechnologyKind.Unknown,"Unknown",null,[],[],[],[],[]);
}

public static partial class GenericSourceDiscovery
{
    private sealed record ProjectInfo(string File,WebTechnologyKind Kind,string Label,string Language,
        string[] Frameworks,string[] References,int RequiredProblems,int Unresolved);
    private sealed record PackageInfo(string Root,string[] Technologies,string[] Managers,bool Build,bool Start,bool ServerEvidence);

    internal static bool IsPhpEvidence(string name) =>
        Paths.Equals(name,"composer.json")||new[]{".php",".php3",".php4",".php5",".php7",".php8",".phtml",".phar",".phps"}
            .Contains(Path.GetExtension(name),Paths);

    private static bool IsFrontendConfiguration(string name) =>
        new[]{"angular.json","tsconfig.json","vue.config.js","vue.config.ts","svelte.config.js","svelte.config.ts",
            "next.config.js","next.config.mjs","next.config.ts","nuxt.config.js","nuxt.config.ts","astro.config.mjs",
            "webpack.config.js","webpack.config.ts"}.Contains(name,Paths)||
        name.StartsWith("vite.config.",StringComparison.OrdinalIgnoreCase);

    private static bool LegacyWebExtension(string file) =>
        new[]{".aspx",".ascx",".ashx",".asmx",".asax",".cshtml",".vbhtml"}.Contains(Path.GetExtension(file),Paths);

    private static string[] FrameworkLabels(string root,string file,XElement xml)
    {
        var value=LiteralFramework(xml);
        if(value is null)
        {
            var legacy=xml.Elements().Where(e=>e.Name.LocalName=="PropertyGroup"&&!e.HasAttributes)
                .SelectMany(e=>e.Elements()).Where(e=>e.Name.LocalName=="TargetFrameworkVersion"&&!e.HasAttributes&&!e.HasElements)
                .Select(e=>e.Value.Trim()).Distinct(Paths).ToArray();
            if(legacy.Length==1)value=legacy[0];
        }
        if(value is null)
        {
            for(var directory=Path.GetDirectoryName(file);directory is not null&&DeploymentPathSafety.Contains(root,directory);
                directory=Path.GetDirectoryName(directory))
            {
                var props=Path.Combine(directory,"Directory.Build.props");
                if(System.IO.File.Exists(props)){value=LiteralFramework(ProjectXml(props));break;}
                if(Paths.Equals(root,directory))break;
            }
        }
        if(string.IsNullOrWhiteSpace(value))return [];
        // Never show unresolved expressions or arbitrary property content as a TFM.
        return value.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Where(x=>Regex.IsMatch(x,@"\A(?:net(?:coreapp|standard)?[0-9]+(?:\.[0-9]+){0,2}(?:-[a-zA-Z0-9.]+)?|v[0-9]+(?:\.[0-9]+){1,2})\z",
                RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            .Distinct(Paths).ToArray();
    }

    private static bool IsClassicWebProject(string file,XElement xml,Dictionary<string,List<string>> groups)
    {
        const string webGuid="349c5851-65df-11da-9384-00065b846f21";
        if(xml.Descendants().Any(e=>e.Name.LocalName=="ProjectTypeGuids"&&e.Value.Contains(webGuid,StringComparison.OrdinalIgnoreCase)))return true;
        if(xml.Descendants().Any(e=>e.Name.LocalName=="Import"&&((string?)e.Attribute("Project")??"")
            .Contains("Microsoft.WebApplication.targets",StringComparison.OrdinalIgnoreCase)))return true;
        bool systemWeb=xml.Descendants().Any(e=>e.Name.LocalName=="Reference"&&
            Paths.Equals(((string?)e.Attribute("Include")??"").Split(',')[0].Trim(),"System.Web"));
        var dir=Path.GetDirectoryName(file)!;
        return systemWeb&&groups["Legacy web configuration"].Any(x=>Paths.Equals(Path.GetDirectoryName(x),dir))&&
            groups["Web entry files"].Any(x=>DeploymentPathSafety.Contains(dir,x)&&LegacyWebExtension(x));
    }

    private static Dictionary<string,ProjectInfo> ReadProjects(string root,Dictionary<string,List<string>> groups,CancellationToken ct)
    {
        if(groups["Projects"].Count>2048)throw new IOException("Too many project manifests; select a smaller source tree.");
        var known=new HashSet<string>(groups["Projects"],Paths);
        var result=new Dictionary<string,ProjectInfo>(Paths);
        foreach(var file in known.OrderBy(x=>x,Paths))
        {
            ct.ThrowIfCancellationRequested();
            var xml=ProjectXml(file);
            if(xml.Name.LocalName!="Project")throw new InvalidDataException("Invalid MSBuild project manifest.");
            var lang=Path.GetExtension(file).ToLowerInvariant() switch {".csproj"=>"C#",".vbproj"=>"VB.NET",".fsproj"=>"F#",_=>"JavaScript/TypeScript"};
            var kind=HasSdk(xml,"Microsoft.NET.Sdk.Web")?WebTechnologyKind.AspNetCore:
                HasSdk(xml,"Microsoft.NET.Sdk.BlazorWebAssembly")?WebTechnologyKind.BlazorWebAssembly:
                IsClassicWebProject(file,xml,groups)?WebTechnologyKind.AspNetFramework:WebTechnologyKind.Unknown;
            var label=kind switch
            {
                WebTechnologyKind.AspNetCore=>"ASP.NET Core",
                WebTechnologyKind.AspNetFramework=>"ASP.NET Framework / System.Web",
                WebTechnologyKind.BlazorWebAssembly=>"Blazor WebAssembly",
                _ when Paths.Equals(Path.GetExtension(file),".esproj")=>"JavaScript MSBuild project",
                _=>"MSBuild project / library"
            };
            var refs=new HashSet<string>(Paths);int required=0,unresolved=0;
            foreach(var item in xml.Descendants().Where(x=>x.Name.LocalName=="ProjectReference"))
            {
                ct.ThrowIfCancellationRequested();
                var include=(string?)item.Attribute("Include");
                if(string.IsNullOrWhiteSpace(include))continue; // Update/Remove are not new references.
                bool conditional=item.AncestorsAndSelf().Any(x=>x.Attributes().Any(a=>a.Name.LocalName=="Condition"));
                if(include.IndexOfAny(new[]{'$','@','%','*','?',';'})>=0){unresolved++;continue;}
                bool valid=false;
                try
                {
                    var path=include.Replace('\\',Path.DirectorySeparatorChar).Replace('/',Path.DirectorySeparatorChar);
                    if(!Path.IsPathRooted(path)&&!path.Contains(':'))
                    {
                        var full=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!,path));
                        // Check containment before accessing any external path.
                        if(DeploymentPathSafety.Contains(root,full)&&!WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root,full))&&known.Contains(full))
                        {
                            refs.Add(DeploymentPathSafety.Normalize(full));valid=true;
                        }
                    }
                }
                catch(Exception ex) when(ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException){ }
                if(!valid){if(conditional)unresolved++;else required++;}
                else if(conditional)unresolved++;
            }
            result.Add(file,new(file,kind,label,lang,FrameworkLabels(root,file,xml),refs.OrderBy(x=>x,Paths).ToArray(),required,unresolved));
        }
        return result;
    }

    private static WebTechnologyEvidence DescribeProjects(string root,Dictionary<string,ProjectInfo> projects,
        string? selected,WebTechnologyKind kind,string name,string? frontend,PackageInfo? package)
    {
        var reachable=new HashSet<string>(Paths);
        if(selected is not null)
        {
            var pending=new Queue<string>();pending.Enqueue(selected);
            while(pending.TryDequeue(out var file))
                if(reachable.Add(file))
                    foreach(var reference in projects[file].References)pending.Enqueue(reference);
        }
        else foreach(var file in projects.Keys)reachable.Add(file);
        var graph=reachable.OrderBy(x=>x,Paths).Select(file=>
        {
            var x=projects[file];
            return new WebProjectEvidence(Path.GetRelativePath(root,file),x.Label,x.Language,x.Frameworks,
                x.References.Select(r=>Path.GetRelativePath(root,r)).ToArray(),x.RequiredProblems,x.Unresolved);
        }).ToArray();
        var findings=new List<string>();
        if(selected is not null)
        {
            findings.Add($"{graph.Length} project(s) in the literal startup dependency graph; architectural layer count is not inferred.");
            if(graph.Any(x=>x.UnresolvedReferenceCount>0))findings.Add("Conditional or dynamic references require actual MSBuild evaluation.");
            if(graph.Any(x=>x.RequiredReferenceProblems>0))findings.Add("Required project reference missing, excluded or outside source.");
            if(kind==WebTechnologyKind.AspNetFramework)findings.Add("Classic MSBuild/.NET Framework web build and IIS runtime are pending engine support.");
            if(kind==WebTechnologyKind.BlazorWebAssembly)findings.Add("Browser WebAssembly publish contract is pending engine support.");
        }
        if(package is not null&&package.ServerEvidence)findings.Add("Frontend has Node/SSR indicators; static output is not assumed.");
        if(package is not null&&package.Managers.Length>1)findings.Add("Conflicting package-manager declarations or lock files require review.");
        return new(kind,name,selected is null?null:Path.GetDirectoryName(selected),
            selected is null?graph.SelectMany(x=>x.Frameworks).Distinct(Paths).ToArray():projects[selected].Frameworks,
            graph,package?.Technologies??[],package?.Managers??[],findings.ToArray());
    }

    private static PackageInfo ReadPackage(string file,Dictionary<string,List<string>> groups)
    {
        using var doc=ReadJson(file);
        var root=doc.RootElement;
        var deps=new HashSet<string>(Paths);
        foreach(var section in new[]{"dependencies","devDependencies","peerDependencies","optionalDependencies"})
            if(Member(root,section,out var entries)&&entries.ValueKind==JsonValueKind.Object)
                foreach(var entry in entries.EnumerateObject())deps.Add(entry.Name);
        var tech=new List<string>();
        void Add(string name,params string[] packages){if(packages.Any(deps.Contains))tech.Add(name);}
        Add("React","react","react-dom");
        Add("Angular","@angular/core","@angular/cli");
        Add("Vue","vue");
        Add("Svelte","svelte");
        Add("SvelteKit","@sveltejs/kit");
        Add("Next.js","next");
        Add("Nuxt","nuxt","nuxt3");
        Add("Astro","astro");
        Add("SolidJS","solid-js");
        Add("Vite","vite");
        Add("Webpack","webpack");
        Add("Parcel","parcel","parcel-bundler");
        Add("TypeScript","typescript");
        Add("Node.js server","express","fastify","koa","@nestjs/core","@hapi/hapi","@angular/ssr","@angular/platform-server",
            "@astrojs/node","@astrojs/vercel","@astrojs/netlify","@sveltejs/adapter-node","@remix-run/node","vite-plugin-ssr","vike");
        var dir=Path.GetDirectoryName(file)!;
        var configs=groups["Frontend configuration"].Where(x=>Paths.Equals(Path.GetDirectoryName(x),dir)).Select(Path.GetFileName).ToArray();
        if(configs.Any(x=>Paths.Equals(x,"angular.json"))&&!tech.Contains("Angular"))tech.Add("Angular");
        if(configs.Any(x=>x?.StartsWith("vite.config.",StringComparison.OrdinalIgnoreCase)==true)&&!tech.Contains("Vite"))tech.Add("Vite");
        if(configs.Any(x=>x?.StartsWith("next.config.",StringComparison.OrdinalIgnoreCase)==true)&&!tech.Contains("Next.js"))tech.Add("Next.js");
        if(configs.Any(x=>x?.StartsWith("nuxt.config.",StringComparison.OrdinalIgnoreCase)==true)&&!tech.Contains("Nuxt"))tech.Add("Nuxt");
        bool build=false,start=false;
        if(Member(root,"scripts",out var scripts)&&scripts.ValueKind==JsonValueKind.Object)
        {
            build=Member(scripts,"build",out var b)&&b.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(b.GetString());
            start=Member(scripts,"start",out var s)&&s.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(s.GetString());
        }
        var managers=new HashSet<string>(Paths);
        if(Member(root,"packageManager",out var manager)&&manager.ValueKind==JsonValueKind.String)
        {
            var value=manager.GetString()??"";
            var id=value.Split('@')[0];
            if(new[]{"npm","pnpm","yarn","bun"}.Contains(id,Paths))managers.Add(id.ToLowerInvariant());
            else if(value.Length>0)managers.Add("unrecognized");
        }
        foreach(var (name,managerId) in new[]{("package-lock.json","npm"),("npm-shrinkwrap.json","npm"),("pnpm-lock.yaml","pnpm"),("yarn.lock","yarn"),("bun.lock","bun"),("bun.lockb","bun")})
            if(System.IO.File.Exists(Path.Combine(dir,name)))managers.Add(managerId);
        bool server=tech.Any(x=>x is "Node.js server" or "Next.js" or "Nuxt" or "SvelteKit")||
            (start&&!build&&Member(root,"main",out var main)&&main.ValueKind==JsonValueKind.String);
        return new(dir,tech.Distinct(Paths).ToArray(),managers.OrderBy(x=>x,Paths).ToArray(),build,start,server);
    }

    internal static string? ReadFrontendOutputDeclaration(string root)=>ReadDeclaration(root,"frontend","output");

    private static bool IsHtml(string path)=>new[]{".html",".htm"}.Contains(Path.GetExtension(path),Paths);

    private static WebTechnologyEvidence DescribeStandalone(string root,Dictionary<string,List<string>> groups,
        Dictionary<string,ProjectInfo> projects,CancellationToken ct)
    {
        // Classic Web Site projects may have no csproj: identify System.Web
        // entry files and a containing web.config, never execute ASPX.
        var legacyRoots=groups["Legacy web configuration"].Select(x=>Path.GetDirectoryName(x)!)
            .Where(dir=>groups["Web entry files"].Any(x=>DeploymentPathSafety.Contains(dir,x)&&LegacyWebExtension(x)))
            .Distinct(Paths).ToArray();
        if(legacyRoots.Length>0)
        {
            var outer=legacyRoots.Where(x=>!legacyRoots.Any(y=>!Paths.Equals(x,y)&&DeploymentPathSafety.Contains(y,x))).ToArray();
            if(outer.Length==1)return new(WebTechnologyKind.AspNetWebsite,"ASP.NET Framework Web Site",outer[0],[],[],[],[],
                ["System.Web-style entry files and web.config found; classic website build and runtime are not yet enabled."]);
            return new(WebTechnologyKind.Ambiguous,"Multiple classic website roots",null,[],[],[],[],[]);
        }
        var manifests=groups["Package manifests"].Where(x=>Paths.Equals(Path.GetFileName(x),"package.json")).ToArray();
        if(manifests.Length>2048)throw new IOException("Too many package manifests; select a smaller source tree.");
        var packages=new List<PackageInfo>();
        foreach(var file in manifests)
        {
            ct.ThrowIfCancellationRequested();
            var package=ReadPackage(file,groups);
            bool html=groups["Web entry files"].Any(x=>IsHtml(x)&&Paths.Equals(Path.GetDirectoryName(x),package.Root));
            bool config=groups["Frontend configuration"].Any(x=>Paths.Equals(Path.GetDirectoryName(x),package.Root)&&!Paths.Equals(Path.GetFileName(x),"tsconfig.json"));
            if((package.Build&&(package.Technologies.Any(x=>x!="TypeScript")||html||config))||package.ServerEvidence)
                packages.Add(package);
        }
        var declaration=ReadDeclaration(root,"frontend","root");
        if(declaration is not null)
        {
            var explicitRoot=RelativeInput(root,declaration,true);
            packages=packages.Where(x=>Paths.Equals(x.Root,explicitRoot)).ToList();
            if(packages.Count!=1)return new(WebTechnologyKind.Unknown,"Declared frontend root not established",explicitRoot,[],[],[],[],
                ["Declared frontend requires a recognized web package; no build is executed."]);
        }
        if(packages.Count>1)return new(WebTechnologyKind.Ambiguous,"Multiple JavaScript web application roots",null,[],[],
            packages.SelectMany(x=>x.Technologies).Distinct(Paths).ToArray(),packages.SelectMany(x=>x.Managers).Distinct(Paths).ToArray(),
            ["Select one application folder or declare frontend.root; no arbitrary package is selected."]);
        if(packages.Count==1)
        {
            var x=packages[0];
            return new(x.ServerEvidence?WebTechnologyKind.JavaScriptServer:WebTechnologyKind.JavaScriptFrontend,
                x.ServerEvidence?"JavaScript web application / Node or SSR indicators":"JavaScript/TypeScript frontend",
                x.Root,[],[],x.Technologies,x.Managers,
                [x.ServerEvidence?"Server-side runtime may be required; static hosting is not assumed.":"Browser build required; output folder and build command need an explicit engine contract."]);
        }
        var htmlFiles=groups["Web entry files"].Where(IsHtml).ToArray();
        if(htmlFiles.Length>0)
        {
            // A standalone HTML page need not be named index.html. Do not select
            // an arbitrary nested site if multiple independent roots exist.
            var dirs=htmlFiles.Select(x=>Path.GetDirectoryName(x)!).Distinct(Paths).ToArray();
            var outer=dirs.Where(x=>!dirs.Any(y=>!Paths.Equals(x,y)&&DeploymentPathSafety.Contains(y,x))).ToArray();
            if(outer.Length==1&&projects.Count==0)
            {
                var names=new List<string>{"HTML"};
                var assets=groups["Browser assets"].Where(x=>DeploymentPathSafety.Contains(outer[0],x)).ToArray();
                if(assets.Any(x=>Paths.Equals(Path.GetExtension(x),".css")))names.Add("CSS");
                if(assets.Any(x=>new[]{".js",".mjs"}.Contains(Path.GetExtension(x),Paths)))names.Add("JavaScript");
                return new(WebTechnologyKind.StaticWeb,"Static website",outer[0],[],[],names.ToArray(),[],
                    ["HTML entry file(s) detected; actual IIS default document and published layout remain to be verified."]);
            }
            if(outer.Length>1&&projects.Count==0)return new(WebTechnologyKind.Ambiguous,"Multiple HTML website roots",null,[],[],["HTML"],[],[]);
        }
        return DescribeProjects(root,projects,null,WebTechnologyKind.Unknown,"No recognized web entry",null,null);
    }
}
