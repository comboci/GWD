using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

internal static class NativePublishCachePolicy
{
    internal static bool IsLocalIncrementalEnvironment(string? ci, string? sdkCi)
    {
        static bool Off(string? value) => string.IsNullOrEmpty(value) || value == "0" ||
            value.Equals("false", StringComparison.OrdinalIgnoreCase);
        return Off(ci) && Off(sdkCi);
    }

    internal static bool IsExplicitOptIn(string project)
    {
        try
        {
            using var input = new StringReader(SourceMetadata.ReadText(project, 1024 * 1024));
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name.LocalName != "Project") return false;
            const string property = "GwdNativeStaticWebAssetsIncremental";
            var declarations = root.Descendants().Where(x => x.Name.LocalName.Equals(property, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (declarations.Length != 1) return false;
            var declaration = declarations[0];
            // Literal top-level project contract only. Never infer eligibility
            // from an imported/conditional/evaluated environment property.
            return declaration.Name.LocalName == property &&
                declaration.Parent is { } group && group.Name.LocalName == "PropertyGroup" &&
                group.Parent == root && !group.HasAttributes && !declaration.HasAttributes &&
                !declaration.HasElements && declaration.Value.Trim() == "true";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or System.Security.SecurityException)
        { return false; }
    }
}
