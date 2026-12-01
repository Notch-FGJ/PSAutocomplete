using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PSAutocomplete;

internal enum HistoryDisposition { Skip, Memory, Disk }
internal sealed class HistoryRules
{
    internal static readonly HistoryRules Default = new([], []);
    private readonly Regex[] _skip, _memory;
    internal HistoryRules(string[] skip, string[] memory)
    {
        static Regex[] Build(string[] patterns) => patterns.Select(p => new Regex(p ?? throw new ArgumentException("History filters must be regex strings."),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100))).ToArray();
        _skip = Build(skip); _memory = Build(memory);
    }
    internal HistoryDisposition Classify(string command, HistoryMode mode)
    {
        if (mode == HistoryMode.Disabled || string.IsNullOrWhiteSpace(command)) return HistoryDisposition.Skip;
        try
        {
            if (_skip.Any(p => p.IsMatch(command))) return HistoryDisposition.Skip;
            return mode == HistoryMode.MemoryOnly || _memory.Any(p => p.IsMatch(command)) ? HistoryDisposition.Memory : HistoryDisposition.Disk;
        }
        catch (RegexMatchTimeoutException) { return HistoryDisposition.Skip; } // Fail closed before adding to memory or disk.
    }
}

internal sealed class HistoryStore
{
    private readonly string _historyPath;
    private readonly List<string> _entries = [];
    private readonly object _lock = new();
    private EditorOptions _options;

    public HistoryStore(string? historyPath = null, EditorOptions? options = null)
    {
        _historyPath = historyPath ?? GetDefaultHistoryPath();
        _options = options ?? new EditorOptions();
        if (_options.HistoryMode == HistoryMode.File) LoadFromFile();
    }
    public static string GetDefaultHistoryPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSAutocomplete", "history.jsonl");
    public void SetPolicy(EditorOptions options)
    {
        lock (_lock)
        {
            var old = _options;
            bool modeChanged = old.HistoryMode != options.HistoryMode;
            _options = options;
            if (modeChanged)
            {
                _entries.Clear();
                if (options.HistoryMode == HistoryMode.File) LoadFromFile();
            }
            else
            {
                if (!old.SkipCommands.SequenceEqual(options.SkipCommands))
                    _entries.RemoveAll(s => options.Rules.Classify(s, options.HistoryMode) == HistoryDisposition.Skip);
                if (old.HistoryDuplicates != options.HistoryDuplicates && options.HistoryDuplicates == HistoryDuplicates.All)
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    _entries.Reverse(); _entries.RemoveAll(s => !seen.Add(s)); _entries.Reverse();
                }
                Trim();
            }
        }
    }
    private void Trim()
    {
        if (_entries.Count > _options.MaxHistory) _entries.RemoveRange(0, _entries.Count - _options.MaxHistory);
    }
    private bool Remember(string command)
    {
        if (_options.HistoryDuplicates != HistoryDuplicates.None && _entries.Count > 0 && _entries[^1] == command) return false;
        if (_options.HistoryDuplicates == HistoryDuplicates.All) _entries.Remove(command);
        _entries.Add(command); Trim(); return true;
    }
    public void Add(string command)
    {
        command = LineBuffer.NormalizeNewlines(command);
        lock (_lock)
        {
            var rule = _options.Rules.Classify(command, _options.HistoryMode);
            if (rule == HistoryDisposition.Skip || !Remember(command) || rule != HistoryDisposition.Disk) return;
            try
            {
                string? dir = Path.GetDirectoryName(_historyPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(_historyPath, JsonSerializer.Serialize(command) + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    public IReadOnlyList<string> RecallNewestFirst()
    {
        lock (_lock)
        {
            var items = new List<string>(_entries.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = _entries.Count - 1; i >= 0; i--)
                if (_options.HistoryDuplicates == HistoryDuplicates.None || seen.Add(_entries[i])) items.Add(_entries[i]);
            return items;
        }
    }
    internal List<string> CompletionPrefixes(string text)
    {
        var matches = new List<string>(4);
        lock (_lock)
        {
            for (int i = _entries.Count - 1, stop = Math.Max(0, _entries.Count - 512); i >= stop && matches.Count < 6; i--)
            {
                string entry = _entries[i];
                if (entry.Length > text.Length && entry.Length <= 4096 && entry.StartsWith(text, StringComparison.OrdinalIgnoreCase)
                    && !matches.Contains(entry, StringComparer.Ordinal)) matches.Add(entry);
            }
        }
        return matches;
    }
    public List<string> Search(string query, int maxCount = 80)
    {
        var prefix = new List<string>(); var substring = new List<string>(); var fuzzy = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                string item = _entries[i];
                if (_options.HistoryDuplicates != HistoryDuplicates.None && !seen.Add(item)) continue;
                if (item.StartsWith(query, StringComparison.OrdinalIgnoreCase)) { prefix.Add(item); if (prefix.Count == maxCount) break; }
                else if (_options.HistoryMatch != HistoryMatch.Prefix && substring.Count < maxCount && item.Contains(query, StringComparison.OrdinalIgnoreCase)) substring.Add(item);
                else if (_options.HistoryMatch == HistoryMatch.Fuzzy && fuzzy.Count < maxCount && Subsequence(query, item)) fuzzy.Add(item);
            }
        }
        return prefix.Concat(substring).Concat(fuzzy).Take(maxCount).ToList();
    }
    private static bool Subsequence(string query, string item)
    {
        int i = 0;
        foreach (char c in item) if (char.ToUpperInvariant(c) == char.ToUpperInvariant(query[i]) && ++i == query.Length) return true;
        return false;
    }
    private void LoadFromFile()
    {
        if (!File.Exists(_historyPath)) return;
        try
        {
            foreach (string line in File.ReadLines(_historyPath, Encoding.UTF8))
            {
                try
                {
                    if (JsonSerializer.Deserialize<string>(line) is not { } text) continue;
                    text = LineBuffer.NormalizeNewlines(text);
                    if (_options.Rules.Classify(text, _options.HistoryMode) != HistoryDisposition.Skip) Remember(text);
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
