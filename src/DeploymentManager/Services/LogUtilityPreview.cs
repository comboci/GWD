using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Preview only; source bytes and exported evidence remain untouched. Stable
// IDs belong to one preview epoch and survive filtering and subsequent reads.
internal sealed class LogUtilityPreview
{
    internal sealed record Entry(long Id, string Text, string Level, bool Complete);
    internal const int MaximumLines = 6000;
    internal const int MaximumCharacters = 500_000;
    private const int MaximumLineCharacters = 16_000;
    private readonly Queue<Entry> _lines = new();
    private readonly HashSet<long> _bookmarks = new();
    private string _partial = "";
    private bool _partialTruncated, _skipInitialFragment;
    private long _nextId = 1;
    private int _characters;

    internal bool OlderLinesHidden { get; private set; }
    internal int BookmarkCount => _bookmarks.Count;

    internal void Reset(bool olderBytesHidden = false)
    {
        _lines.Clear(); _bookmarks.Clear();
        _partial = ""; _partialTruncated = false;
        _characters = 0; _nextId = 1;
        OlderLinesHidden = _skipInitialFragment = olderBytesHidden;
    }

    // Only a standalone zero count is benign; "0 error" is also a suffix
    // of "10 errors". Continue looking for diagnostics elsewhere on the line.
    private static readonly Regex ZeroErrorCount = new(
        @"(?<![\p{L}\p{N}_])0\s+Errors?\b(?:\(s\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ZeroWarningCount = new(
        @"(?<![\p{L}\p{N}_])0\s+Warnings?\b(?:\(s\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Classify(string text)
    {
        bool Has(string term) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
        bool HasDiagnostic(string term, Regex zeroCount) => Has(term) &&
            zeroCount.Replace(text, "").Contains(term, StringComparison.OrdinalIgnoreCase);
        if (Has("[ERROR]") || Has("[FAIL]") || HasDiagnostic("error", ZeroErrorCount) ||
            Has("failed") || Has("exception") || Has("unsuccessful")) return "Error";
        if (HasDiagnostic("warning", ZeroWarningCount) || Has("[WARN]") || Has("[CANCEL]") || Has("cancelled")) return "Warning";
        if (Has("[SUCCESS]") || Has("successful") || Has("success") || Has("PASS")) return "Success";
        if (Has("[STAGE-START]") || Has("[STAGE-END]") || Has("[STAGE-SEPARATOR]")) return "Stage";
        return "Info";
    }

    internal void Append(string text)
    {
        var start = 0;
        if (_skipInitialFragment)
        {
            // A tail can start inside a line. Do not present an arbitrary
            // suffix as a complete line or let it become a bookmark.
            var newline = text.IndexOf('\n');
            if (newline < 0) return;
            _skipInitialFragment = false;
            start = newline + 1;
        }
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            var length = (end < 0 ? text.Length : end) - start;
            var available = Math.Max(0, MaximumLineCharacters - _partial.Length);
            var take = Math.Min(available, length);
            if (take > 0) _partial += text.Substring(start, take);
            if (take < length) _partialTruncated = true;
            if (end < 0) break;
            var line = DisplayPartial();
            var entry = new Entry(_nextId++, line, Classify(line), true);
            _lines.Enqueue(entry);
            _characters += line.Length;
            _partial = ""; _partialTruncated = false;
            while (_lines.Count > MaximumLines || _characters > MaximumCharacters)
            {
                var old = _lines.Dequeue();
                _characters -= old.Text.Length;
                _bookmarks.Remove(old.Id);
                OlderLinesHidden = true;
            }
            start = end + 1;
        }
    }

    private string DisplayPartial() => _partial.TrimEnd('\r') +
        (_partialTruncated ? " … [line preview truncated; original retained]" : "");

    internal Entry[] Snapshot()
    {
        if (_partial.Length == 0 && !_partialTruncated) return _lines.ToArray();
        var pending = DisplayPartial();
        return _lines.Append(new Entry(_nextId, pending, Classify(pending), false)).ToArray();
    }

    internal bool IsBookmarked(long id) => _bookmarks.Contains(id);

    internal bool ToggleBookmark(long id)
    {
        if (_bookmarks.Remove(id)) return false;
        if (!_lines.Any(x => x.Id == id)) return false;
        _bookmarks.Add(id);
        return true;
    }

    internal Entry[] Filter(string category, string query, bool filterText)
    {
        bool Matches(Entry entry)
        {
            bool Has(string term) => entry.Text.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (filterText && query.Length > 0 && !Has(query)) return false;
            return category switch
            {
                "Errors" => entry.Level == "Error",
                "Warnings" => entry.Level == "Warning",
                "Success" => entry.Level == "Success",
                "IIS" => Has("IIS"),
                "SQL" => Has("SQL"),
                "Build" => Has("build") || Has("publish"),
                "Bookmarks" => entry.Complete && IsBookmarked(entry.Id),
                _ => true
            };
        }
        return Snapshot().Where(Matches).ToArray();
    }
}
