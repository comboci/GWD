using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Keep the native summary separate from wall-clock pipeline stages. The text
// is a bounded diagnostic, not a claim of exclusive compiler or child CPU time.
internal static class MsBuildTimingSummary
{
    internal static string Capture(string output)
    {
        var headings = new HashSet<string>(StringComparer.Ordinal)
        {
            "Project Evaluation Performance Summary:", "Project Performance Summary:",
            "Target Performance Summary:", "Task Performance Summary:"
        };
        var sections = new List<string>();
        List<(long Milliseconds, string Text)>? rows = null;
        string? heading = null;
        void Finish()
        {
            if (heading is null || rows is null) return;
            sections.Add(heading);
            foreach (var row in rows.OrderByDescending(x => x.Milliseconds).Take(40))
                sections.Add(row.Text);
            if (rows.Count > 40) sections.Add($"  ... {rows.Count - 40} additional rows in Current Log.");
        }
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var value = line.Trim();
            if (headings.Contains(value))
            {
                Finish();
                heading = value;
                rows = new();
                continue;
            }
            if (rows is null) continue;
            var match = Regex.Match(value, @"^(\d+)\s+ms\s+(.+?)\s+\d+\s+calls?\s*$", RegexOptions.CultureInvariant);
            if (match.Success && long.TryParse(match.Groups[1].Value, out var milliseconds))
                rows.Add((milliseconds, SecretRedactor.Redact(value)));
            else if (value.Length != 0)
            {
                Finish();
                rows = null;
                heading = null;
            }
        }
        Finish();
        return sections.Count == 0
            ? "No MSBuild performance summary was captured; inspect Current Log. Output format or interrupted build may limit evidence."
            : string.Join(Environment.NewLine, sections);
    }
}
