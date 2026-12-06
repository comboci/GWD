using System.Text;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// SQL Server GO is a client-side batch separator, not T-SQL. Track quoted
// strings/identifiers and nested comments; never split their embedded GO text.
// SQLCMD shell/file directives and repeated GO are deliberately unsupported.
internal static class SqlUtilityScriptBatches
{
    internal const int MaximumCharacters = 1_000_000;
    private static readonly Regex Go = new(@"^\s*GO(?:\s+(\d+))?\s*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static string[] Parse(string script)
    {
        if (string.IsNullOrWhiteSpace(script) || script.Length > MaximumCharacters)
            throw new ArgumentException("Enter a nonempty SQL script of at most 1,000,000 characters.");
        var result = new List<string>();
        var batch = new StringBuilder();
        var quote = '\0';
        var block = 0;
        using var lines = new StringReader(script);
        void Commit()
        {
            if (!string.IsNullOrWhiteSpace(batch.ToString())) result.Add(batch.ToString());
            batch.Clear();
            if (result.Count > 100) throw new ArgumentException("Maximum 100 SQL batches per execution.");
        }
        while (lines.ReadLine() is { } line)
        {
            if (quote == '\0' && block == 0)
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith(':') || trimmed.StartsWith("!!", StringComparison.Ordinal))
                    throw new ArgumentException("SQLCMD directives and shell escapes are not supported.");
                var match = Go.Match(line);
                if (match.Success)
                {
                    if (match.Groups[1].Success && match.Groups[1].Value != "1")
                        throw new ArgumentException("GO repetition is not supported. Use explicit batches.");
                    Commit(); continue;
                }
            }
            batch.AppendLine(line);
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                var next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (block > 0)
                {
                    if (ch == '/' && next == '*') { block++; i++; }
                    else if (ch == '*' && next == '/') { block--; i++; }
                    continue;
                }
                if (quote != '\0')
                {
                    if (ch == quote)
                    {
                        if (next == quote) i++;
                        else quote = '\0';
                    }
                    continue;
                }
                if (ch == '-' && next == '-') break;
                if (ch == '/' && next == '*') { block++; i++; continue; }
                if (ch is '\'' or '"') quote = ch;
                else if (ch == '[') quote = ']';
            }
        }
        if (quote != '\0' || block != 0) throw new ArgumentException("Unclosed quoted string, identifier or SQL comment.");
        Commit();
        if (result.Count == 0) throw new ArgumentException("There is no SQL batch to execute.");
        return result.ToArray();
    }
}
