using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

// Read-only ANCM hosting metadata, not a command executor or project-name
// adapter. Never choose an arbitrary dependency DLL as the application.
public sealed record PublishedWebApplication(string ApplicationBinary,int FrameworkMajor,bool HasStaticRoot,bool FrameworkDependent)
{
    public static PublishedWebApplication Inspect(string folder) => Inspect(folder, inspectTree: true);

    internal static PublishedWebApplication Inspect(string folder, bool inspectTree)
    {
        var root=DeploymentPathSafety.Normalize(Path.GetFullPath(folder));
        if (inspectTree)
        {
            DeploymentPathSafety.RequirePlainTree(root);
            if(Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).Any(x=>GenericSourceDiscovery.IsPhpEvidence(Path.GetFileName(x))))
                throw new InvalidDataException("PHP or mixed PHP payloads are outside the supported deployment scope.");
        }
        var config=DeploymentPathSafety.RelativeFile(root,"web.config");
        if(!File.Exists(config)||new FileInfo(config).Length>1024*1024)
            throw new InvalidDataException("A readable bounded web.config is required.");
        using var reader=XmlReader.Create(config,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=1024*1024});
        var xml=XDocument.Load(reader);
        var handlers=xml.Descendants("aspNetCore").ToArray();
        if(handlers.Length!=1)throw new InvalidDataException("Expected exactly one ASP.NET Core hosting entry in web.config.");
        var host=handlers[0];
        var process=((string?)host.Attribute("processPath")??"").Trim();
        var args=((string?)host.Attribute("arguments")??"").Trim();
        bool dependent=process.Equals("dotnet",StringComparison.OrdinalIgnoreCase)||process.Equals("dotnet.exe",StringComparison.OrdinalIgnoreCase);
        string entry;
        if(dependent)
        {
            // Generated framework-dependent publish uses .\App.dll or
            // ".\App.dll". Inspect only the first entry token; never execute args.
            var token=Regex.Match(args,@"\A(?:""(?<entry>[^""]+)""|(?<entry>[^\s""]+))(?:\s|$)");
            if(!token.Success)throw new InvalidDataException("dotnet hosting entry is missing.");
            entry=token.Groups["entry"].Value;
        }
        else entry=process;
        entry=entry.Replace('\\','/');
        if(entry.StartsWith("./",StringComparison.Ordinal))entry=entry[2..];
        if(entry.Length==0||entry.Contains('/')||entry.Contains(':')||entry.IndexOfAny(Path.GetInvalidFileNameChars())>=0||
            !entry.EndsWith(dependent?".dll":".exe",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Hosting entry must be a local application DLL or EXE at the publish root.");
        var binary=DeploymentPathSafety.RelativeFile(root,entry);
        if(!File.Exists(binary)||new FileInfo(binary).Length==0)
            throw new InvalidDataException("The startup application named in web.config is missing or empty.");
        var stem=Path.GetFileNameWithoutExtension(entry);
        var runtime=DeploymentPathSafety.RelativeFile(root,stem+".runtimeconfig.json");
        var deps=DeploymentPathSafety.RelativeFile(root,stem+".deps.json");
        if(dependent&&(!File.Exists(runtime)||!File.Exists(deps)))
            throw new InvalidDataException("Framework-dependent hosting requires the matching runtimeconfig and deps files.");
        int major=0;
        if(File.Exists(runtime))
        {
            if(new FileInfo(runtime).Length>1024*1024)throw new InvalidDataException("Runtime metadata is oversized.");
            using var doc=JsonDocument.Parse(File.ReadAllText(runtime),new JsonDocumentOptions{MaxDepth=32});
            if(!doc.RootElement.TryGetProperty("runtimeOptions",out var options)||options.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Invalid runtimeOptions metadata.");
            var tfm=options.TryGetProperty("tfm",out var tf)&&tf.ValueKind==JsonValueKind.String?tf.GetString()??"":"";
            var match=Regex.Match(tfm,@"\Anet(?<major>[0-9]+)\.[0-9]+(?:-[a-zA-Z0-9.]+)?\z");
            if(match.Success&&int.TryParse(match.Groups["major"].Value,out var n))major=n;
            if(dependent&&major<5)throw new InvalidDataException("Unsupported or unverified ASP.NET Core runtime target.");
        }
        return new(entry,major,Directory.Exists(Path.Combine(root,"wwwroot")),dependent);
    }
}
