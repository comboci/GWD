using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private enum CompileProjectKind { Sdk, Classic }

    private static bool IsCompileProject(string file) =>
        Path.GetExtension(file).ToLowerInvariant() is ".csproj" or ".vbproj" or ".fsproj";

    private static bool IsCompileSolution(string file) =>
        Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx";

    private static XElement ReadCompileXml(string path)
    {
        using var content = new StringReader(SourceMetadata.ReadText(path, 8 * 1024 * 1024));
        using var reader = XmlReader.Create(content,
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader).Root ?? throw new IOException("Empty project or solution document.");
    }

    private static CompileProjectKind ProjectKind(string path)
    {
        var xml = ReadCompileXml(path);
        if (xml.Name.LocalName != "Project") throw new IOException("Invalid MSBuild project document.");
        return xml.Attribute("Sdk") is not null ||
            xml.Elements().Any(x => x.Name.LocalName == "Sdk" ||
                (x.Name.LocalName == "Import" && x.Attribute("Sdk") is not null))
            ? CompileProjectKind.Sdk : CompileProjectKind.Classic;
    }

    private static CompileProjectKind SelectCompileTool(string root, string input, CancellationToken ct)
    {
        if (IsCompileProject(input)) return ProjectKind(input);
        if (!IsCompileSolution(input)) throw new IOException("Choose a supported project or solution.");
        var directory = Path.GetDirectoryName(input)!;
        IEnumerable<string> members;
        if (input.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var solution = ReadCompileXml(input);
            if (solution.Name.LocalName != "Solution") throw new IOException("Invalid solution XML.");
            members = solution.Descendants().Where(x => x.Name.LocalName == "Project")
                .Select(x => (string?)x.Attribute("Path") ?? throw new IOException("A solution project is missing its path."));
        }
        else
        {
            var source = SourceMetadata.ReadText(input, 8 * 1024 * 1024);
            var projectLine = new Regex("^Project\\(\"(?<kind>[^\"]+)\"\\)\\s*=\\s*\"[^\"]+\",\\s*\"(?<path>[^\"]+)\"",
                RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
            string[] solutionFolders = ["{2150E333-8FDC-42A3-9474-1A3956D46DE8}", "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}"];
            var projects = projectLine.Matches(source).Cast<Match>().ToArray();
            if (projects.Length != Regex.Matches(source, "^Project\\(", RegexOptions.Multiline).Count)
                throw new IOException("Solution contains an unsupported project declaration.");
            members = projects.Where(x => !solutionFolders.Contains(x.Groups["kind"].Value, StringComparer.OrdinalIgnoreCase))
                .Select(x => x.Groups["path"].Value);
        }

        var count = 0;
        var classic = false;
        foreach (var member in members)
        {
            ct.ThrowIfCancellationRequested();
            var path = RequireCompileInput(root, Path.Combine(directory, member));
            if (!IsCompileProject(path) || !File.Exists(path))
                throw new IOException("Solution contains a missing or unsupported project. Choose a supported project directly.");
            classic |= ProjectKind(path) == CompileProjectKind.Classic;
            count++;
        }
        if (count == 0) throw new IOException("No supported projects were found in the solution.");
        return classic ? CompileProjectKind.Classic : CompileProjectKind.Sdk;
    }
}
