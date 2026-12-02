using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

// Data-only discovery. It never runs project scripts, MSBuild, database
// migrations or arbitrary instructions from documents, and never returns
// connection-string values. Mutation remains in the deployment engine.
public sealed record SourceDiscoveryResult(string Root,string? StartupProject,string[] WebProjects,
    int FrameworkMajor,bool RequiresNode,string? FrontendRoot,bool Ready,string Detail,
    IReadOnlyDictionary<string,string[]> Evidence);

public static class GenericSourceDiscovery
{
    private static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> MetadataNames=new(Paths)
    {
        "web.config","global.json","Directory.Build.props","Directory.Build.targets",
        "Directory.Packages.props","NuGet.Config","package.json","package-lock.json",
        "pnpm-lock.yaml","yarn.lock","deployment.manifest.json","gwd-deployment.json",
        "nsp-portfolio-release.json","BUILD-METADATA.json"
    };
    private const int MaxEntries=250000;
    private const int MaxMetadataBytes=2*1024*1024;

    private static string BoundedText(string path)
    {
        DeploymentPathSafety.Normalize(path);
        var info=new FileInfo(path);
        if(!info.Exists||info.Length>MaxMetadataBytes)
            throw new IOException("Missing or oversized source metadata: "+Path.GetFileName(path));
        return File.ReadAllText(path);
    }

    private static XElement ProjectXml(string path)
    {
        using var input=new StringReader(BoundedText(path));
        using var reader=XmlReader.Create(input,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
        return XDocument.Load(reader).Root??throw new InvalidDataException("Empty project manifest.");
    }

    private static JsonDocument ReadJson(string path)=>JsonDocument.Parse(BoundedText(path),
        new JsonDocumentOptions{MaxDepth=32,AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});

    private static bool Member(JsonElement element,string name,out JsonElement result)
    {
        result=default;
        if(element.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Expected a deployment metadata object.");
        var members=element.EnumerateObject().Where(x=>Paths.Equals(x.Name,name)).ToArray();
        if(members.Length>1)throw new InvalidDataException("Ambiguous deployment metadata field: "+name);
        if(members.Length==0)return false;
        result=members[0].Value;return true;
    }

    private static string? ReadDeclaration(string root,string group,string key)
    {
        var path=Path.Combine(root,"deployment.manifest.json");
        if(!File.Exists(path))return null;
        using var doc=ReadJson(path);
        if(!Member(doc.RootElement,"schemaVersion",out var schema)||!schema.TryGetInt32(out int n)||n!=1)
            throw new InvalidDataException("Unsupported deployment manifest schema.");
        if(!Member(doc.RootElement,group,out var section))return null;
        if(!Member(section,key,out var item))return null;
        if(item.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(item.GetString()))
            throw new InvalidDataException("Missing literal deployment manifest field: "+group+"."+key);
        return item.GetString()!.Trim();
    }

    private static string RelativeInput(string root,string relative,bool allowRoot=false)
    {
        var value=relative.Replace('\\','/');
        if(allowRoot&&value==".")return root;
        if(Path.IsPathRooted(value)||value.Contains(':')||value.Split('/').Any(x=>x is "" or "." or "..")||
            WorkspaceSynchronizer.IsExcluded(value))
            throw new InvalidDataException("Deployment manifest input must be a literal non-excluded relative source path.");
        var full=DeploymentPathSafety.Normalize(Path.Combine(root,value));
        if(!DeploymentPathSafety.Contains(root,full))throw new InvalidDataException("Deployment manifest input escapes source root.");
        return full;
    }

    private static bool IsWebProject(string file)
    {
        var xml=ProjectXml(file);
        return xml.Name.LocalName=="Project"&&
            ((xml.Attribute("Sdk")?.Value??"").Split(';').Any(v=>Paths.Equals(v.Trim(),"Microsoft.NET.Sdk.Web"))||
            xml.Elements().Any(e=>e.Name.LocalName=="Sdk"&&Paths.Equals((string?)e.Attribute("Name"),"Microsoft.NET.Sdk.Web")));
    }

    private static string? LiteralFramework(XElement project)
    {
        var values=project.Elements().Where(e=>e.Name.LocalName=="PropertyGroup"&&!e.HasAttributes)
            .SelectMany(e=>e.Elements()).Where(e=>e.Name.LocalName is "TargetFramework" or "TargetFrameworks")
            .Where(e=>!e.HasAttributes&&!e.HasElements).Select(e=>e.Value.Trim()).Distinct(Paths).ToArray();
        return values.Length==1?values[0]:null;
    }

    private static int FrameworkMajor(string root,string project)
    {
        string? value=LiteralFramework(ProjectXml(project));
        if(value is null)
        {
            for(var directory=Path.GetDirectoryName(project);directory is not null&&DeploymentPathSafety.Contains(root,directory);
                directory=Path.GetDirectoryName(directory))
            {
                var props=Path.Combine(directory,"Directory.Build.props");
                if(File.Exists(props)){value=LiteralFramework(ProjectXml(props));break;}
                if(Paths.Equals(root,directory))break;
            }
        }
        if(string.IsNullOrWhiteSpace(value))return 0;
        var majors=new List<int>();
        foreach(var framework in value.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var match=Regex.Match(framework,@"\Anet(?<major>[0-9]+)\.[0-9]+(?:-[a-zA-Z0-9.]+)?\z");
            if(!match.Success||!int.TryParse(match.Groups["major"].Value,out var major)||major<5)return 0;
            majors.Add(major);
        }
        return majors.Distinct().Count()==1?majors[0]:0;
    }

    private static bool BuildPackage(string file)
    {
        using var doc=ReadJson(file);
        if(!Member(doc.RootElement,"scripts",out var scripts))return false;
        return Member(scripts,"build",out var build)&&build.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(build.GetString());
    }

    public sealed record FrontendEvidence(bool Required,string? Root,string Detail);

    public static FrontendEvidence FindFrontend(string root,string project,IEnumerable<string>? packages=null)
    {
        root=DeploymentPathSafety.Normalize(Path.GetFullPath(root));
        project=DeploymentPathSafety.Normalize(Path.GetFullPath(project));
        if(!DeploymentPathSafety.Contains(root,project))throw new InvalidDataException("Startup project is outside the source root.");
        var directory=Path.GetDirectoryName(project)!;
        var declared=ReadDeclaration(root,"frontend","root");
        if(declared is not null)
        {
            var folder=RelativeInput(root,declared,true);
            if(!DeploymentPathSafety.Contains(directory,folder)&&ReadDeclaration(root,"backend","project") is null)
                return new(true,null,"A frontend outside the startup project requires explicit backend.project and frontend.root declarations.");
            var file=Path.Combine(folder,"package.json");
            if(!File.Exists(file)||!BuildPackage(file))
                return new(true,null,"Declared frontend has no valid npm build script.");
            return new(true,folder,"Frontend selected by deployment manifest.");
        }
        var input=packages??WorkspaceSynchronizer.EnumerateSourceManifests(directory,"package.json");
        var candidates=input.Where(p=>DeploymentPathSafety.Contains(directory,Path.GetFullPath(p)))
            .Where(p=>!WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root,p)))
            .Where(BuildPackage).Select(p=>Path.GetDirectoryName(p)!).Distinct(Paths).OrderBy(x=>x,Paths).ToArray();
        if(candidates.Length==1)return new(true,candidates[0],"Unique npm build project associated with startup project.");
        if(candidates.Length>1)return new(true,null,"Multiple associated npm build projects; declare frontend.root in deployment.manifest.json.");
        var text=BoundedText(project);
        bool required=text.Contains("npm ",StringComparison.OrdinalIgnoreCase)||text.Contains("ClientApp",StringComparison.OrdinalIgnoreCase)||
            text.Contains("package.json",StringComparison.OrdinalIgnoreCase);
        return new(required,null,required?"The startup project references Node but no supported npm build project was identified.":"No associated npm build project required.");
    }

    public static bool IsDeclaredFrontend(string root,string project,string frontend)
    {
        var declaredBackend=ReadDeclaration(root,"backend","project");
        var declaredFrontend=ReadDeclaration(root,"frontend","root");
        return declaredBackend is not null&&declaredFrontend is not null&&
            Paths.Equals(RelativeInput(root,declaredBackend),Path.GetFullPath(project))&&
            Paths.Equals(RelativeInput(root,declaredFrontend,true),Path.GetFullPath(frontend));
    }

    private static Dictionary<string,List<string>> Inventory(string root,CancellationToken ct)
    {
        var groups=new Dictionary<string,List<string>>(StringComparer.Ordinal)
        {
            ["Solutions"]=[],["Projects"]=[],["Configuration"]=[],["Package manifests"]=[],
            ["Build scripts"]=[],["Publish profiles"]=[],["Migrations"]=[],["Deployment manifests"]=[],
            ["Runtime metadata"]=[],["Static assets"]=[],["Persistent data candidates"]=[],["Documentation"]=[]
        };
        var pending=new Queue<string>();pending.Enqueue(root);int visited=0;
        while(pending.TryDequeue(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach(var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if(++visited>MaxEntries)throw new IOException("Source discovery limit reached; choose the actual project/repository root.");
                var attr=File.GetAttributes(entry);
                if((attr&FileAttributes.ReparsePoint)!=0)continue;
                var name=Path.GetFileName(entry);
                if((attr&FileAttributes.Directory)!=0)
                {
                    if(WorkspaceSynchronizer.IsExcludedDirectoryName(name))continue;
                    if(name.Equals("wwwroot",StringComparison.OrdinalIgnoreCase)||name.Equals("static",StringComparison.OrdinalIgnoreCase)||name.Equals("public",StringComparison.OrdinalIgnoreCase))
                        groups["Static assets"].Add(entry);
                    if(new[]{"data","assets","uploads","documents","logs","backups"}.Contains(name,Paths))
                        groups["Persistent data candidates"].Add(entry);
                    pending.Enqueue(entry);continue;
                }
                var ext=Path.GetExtension(name);
                if(new[]{".sln",".slnx"}.Contains(ext,Paths))groups["Solutions"].Add(entry);
                if(new[]{".csproj",".fsproj",".vbproj"}.Contains(ext,Paths))groups["Projects"].Add(entry);
                if(name.StartsWith("appsettings",StringComparison.OrdinalIgnoreCase)&&Paths.Equals(ext,".json")||
                    MetadataNames.Contains(name)&&new[]{".config",".props",".targets"}.Contains(ext,Paths))
                    groups["Configuration"].Add(entry);
                if(new[]{"package.json","package-lock.json","pnpm-lock.yaml","yarn.lock","Directory.Packages.props"}.Contains(name,Paths))
                    groups["Package manifests"].Add(entry);
                if(new[]{".ps1",".cmd",".bat",".sh"}.Contains(ext,Paths)||name.StartsWith("vite.config.",StringComparison.OrdinalIgnoreCase))
                    groups["Build scripts"].Add(entry);
                if(Paths.Equals(ext,".pubxml"))groups["Publish profiles"].Add(entry);
                if(Paths.Equals(ext,".sql")||Path.GetRelativePath(root,entry).Split(Path.DirectorySeparatorChar).Any(x=>Paths.Equals(x,"Migrations")))
                    groups["Migrations"].Add(entry);
                if(new[]{"deployment.manifest.json","gwd-deployment.json","nsp-portfolio-release.json","BUILD-METADATA.json"}.Contains(name,Paths))
                    groups["Deployment manifests"].Add(entry);
                if(Paths.Equals(name,"global.json")||name.EndsWith(".runtimeconfig.json",StringComparison.OrdinalIgnoreCase)||name.EndsWith(".deps.json",StringComparison.OrdinalIgnoreCase))
                    groups["Runtime metadata"].Add(entry);
                if(new[]{".db",".sqlite",".sqlite3",".mdb",".accdb"}.Contains(ext,Paths))groups["Persistent data candidates"].Add(entry);
                if(new[]{".md",".rst",".txt"}.Contains(ext,Paths)&&Regex.IsMatch(name,"readme|deploy|install|setup|hosting",RegexOptions.IgnoreCase))
                    groups["Documentation"].Add(entry);
            }
        }
        return groups;
    }

    public static SourceDiscoveryResult Inspect(string folder,string? preferredProject=null,CancellationToken ct=default)
    {
        if(!Directory.Exists(folder))return new(folder,null,[],0,false,null,false,"Source folder is unavailable.",new Dictionary<string,string[]>());
        var root=DeploymentPathSafety.Normalize(Path.GetFullPath(folder));
        var groups=Inventory(root,ct);
        var evidence=groups.ToDictionary(x=>x.Key,x=>x.Value.Select(p=>Path.GetRelativePath(root,p)).OrderBy(p=>p,Paths).ToArray(),StringComparer.Ordinal);
        var web=groups["Projects"].Where(p=>Paths.Equals(Path.GetExtension(p),".csproj")).Where(IsWebProject).OrderBy(p=>p,Paths).ToArray();
        SourceDiscoveryResult Missing(string detail)=>new(root,null,web,0,false,null,false,detail,evidence);
        var declared=ReadDeclaration(root,"backend","project");
        string? selected=null;
        if(declared is not null)
        {
            var path=RelativeInput(root,declared);
            selected=web.SingleOrDefault(x=>Paths.Equals(x,path));
            if(selected is null)return Missing("Declared backend.project is missing or is not a supported ASP.NET Core Web project.");
            if(!string.IsNullOrWhiteSpace(preferredProject)&&!Paths.Equals(Path.GetFullPath(preferredProject),selected))
                return Missing("Saved startup project conflicts with deployment.manifest.json; choose the declared project.");
        }
        else if(!string.IsNullOrWhiteSpace(preferredProject))
        {
            selected=web.SingleOrDefault(x=>Paths.Equals(x,Path.GetFullPath(preferredProject)));
            if(selected is null)return Missing("Saved startup project is unavailable; choose a current candidate.");
        }
        else if(web.Length==1)selected=web[0];
        else return Missing(web.Length==0?"No supported ASP.NET Core Web project detected.":"Multiple web projects detected. Select the intended startup project in this stage.");
        ct.ThrowIfCancellationRequested();
        var major=FrameworkMajor(root,selected);
        var frontend=FindFrontend(root,selected,groups["Package manifests"].Where(p=>Paths.Equals(Path.GetFileName(p),"package.json")));
        var ready=major>0&&(!frontend.Required||frontend.Root is not null);
        var detail=major==0?"Target framework cannot be established from literal project metadata; SDK evaluation is required.":frontend.Detail;
        return new(root,selected,web,major,frontend.Required,frontend.Root,ready,detail,evidence);
    }
}
