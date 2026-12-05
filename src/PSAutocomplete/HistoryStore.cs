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
    // Identity is the entire command, including case. Finding that command is case-insensitive.
    private static readonly StringComparer Identity = StringComparer.Ordinal;
    private const StringComparison QueryComparison = StringComparison.OrdinalIgnoreCase;
    private readonly string _historyPath;
    private readonly string? _psReadLinePath;
    private readonly LinkedList<string> _entries = new(); // Oldest first, newest at the tail.
    private Dictionary<string, LinkedListNode<string>>? _byCommand; // All only.
    private readonly object _lock = new();
    private EditorOptions _options;

    public HistoryStore(string? historyPath = null, EditorOptions? options = null, string? psReadLinePath = null)
    {
        _historyPath = historyPath ?? GetDefaultHistoryPath();
        _psReadLinePath = psReadLinePath ?? (string.Equals(Path.GetFullPath(_historyPath), GetDefaultHistoryPath(), StringComparison.OrdinalIgnoreCase)
            ? GetDefaultPSReadLineHistoryPath() : null);
        _options = options ?? new EditorOptions();
        RebuildIndex();
        if (_options.HistoryMode == HistoryMode.File) LoadAll();
    }
    public static string GetDefaultHistoryPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSAutocomplete", "history.jsonl");
    public static string GetDefaultPSReadLineHistoryPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt");
    public void SetPolicy(EditorOptions options)
    {
        lock (_lock)
        {
            var old = _options;
            bool reload = old.HistoryMode != options.HistoryMode
                || (options.HistoryMode == HistoryMode.File && old.InheritPSReadLineHistory != options.InheritPSReadLineHistory);
            _options = options;
            if (reload) _entries.Clear();
            else if (!old.SkipCommands.SequenceEqual(options.SkipCommands))
            {
                for (var node = _entries.First; node != null;)
                {
                    var next = node.Next;
                    if (options.Rules.Classify(node.Value, options.HistoryMode) == HistoryDisposition.Skip) Remove(node);
                    node = next;
                }
            }
            if (reload || old.HistoryDuplicates != options.HistoryDuplicates) RebuildIndex();
            Trim();
            if (reload && options.HistoryMode == HistoryMode.File) LoadAll();
        }
    }
    private void RebuildIndex()
    {
        _byCommand = _options.HistoryDuplicates == HistoryDuplicates.All ? new(Identity) : null;
        if (_byCommand == null) return;
        // Switching to All preserves the newest occurrence, before applying the capacity limit.
        for (var node = _entries.Last; node != null;)
        {
            var previous = node.Previous;
            if (!_byCommand.TryAdd(node.Value, node)) _entries.Remove(node); // The indexed node stays.
            node = previous;
        }
    }
    private void Remove(LinkedListNode<string> node)
    {
        _byCommand?.Remove(node.Value);
        _entries.Remove(node);
    }
    private void Trim()
    {
        while (_entries.Count > _options.MaxHistory) Remove(_entries.First!);
    }
    private bool Remember(string command)
    {
        if (_options.HistoryDuplicates != HistoryDuplicates.None && Identity.Equals(_entries.Last?.Value, command)) return false;
        if (_byCommand != null && _byCommand.TryGetValue(command, out var node))
        {
            _entries.Remove(node);
            _entries.AddLast(node);
            return true; // A nonconsecutive repeat still appends to JSONL to persist the new order.
        }
        var added = _entries.AddLast(command);
        _byCommand?.Add(command, added);
        Trim();
        return true;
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
    // All is unique in storage; None intentionally exposes repeated executions in recall/search.
    private HashSet<string>? ViewSeenSet() => _options.HistoryDuplicates == HistoryDuplicates.Consecutive ? new(Identity) : null;

    public IReadOnlyList<string> RecallNewestFirst()
    {
        lock (_lock)
        {
            var items = new List<string>(_entries.Count);
            var seen = ViewSeenSet();
            for (var node = _entries.Last; node != null; node = node.Previous)
                if (seen == null || seen.Add(node.Value)) items.Add(node.Value);
            return items;
        }
    }
    internal List<string> CompletionPrefixes(string text)
    {
        var matches = new List<string>(4);
        lock (_lock)
        {
            int scanned = 0;
            for (var node = _entries.Last; node != null && scanned < 512 && matches.Count < 6; node = node.Previous, scanned++)
            {
                string entry = node.Value;
                if (entry.Length > text.Length && entry.Length <= 4096 && entry.StartsWith(text, QueryComparison)
                    && !matches.Contains(entry, Identity)) matches.Add(entry);
            }
        }
        return matches;
    }
    internal string? FindInlinePrediction(string prefix)
    {
        if (prefix.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(prefix) || prefix.Contains('\n')) return null;
        lock (_lock)
        {
            for (var node = _entries.Last; node != null; node = node.Previous)
            {
                string entry = node.Value;
                if (entry.Length > prefix.Length && entry.Length <= 4096 && !entry.Contains('\n')
                    && entry.StartsWith(prefix, QueryComparison))
                    return entry[prefix.Length..];
            }
        }
        return null;
    }
    public List<string> Search(string query, int maxCount = 80, IReadOnlySet<string>? excluded = null)
    {
        if (maxCount <= 0) return [];
        var prefix = new List<string>(); var substring = new List<string>(); var fuzzy = new List<string>();
        lock (_lock)
        {
            var seen = ViewSeenSet();
            for (var node = _entries.Last; node != null; node = node.Previous)
            {
                string item = node.Value;
                List<string> group;
                if (item.StartsWith(query, QueryComparison)) group = prefix;
                else if (_options.HistoryMatch == HistoryMatch.Prefix || substring.Count == maxCount) continue;
                else if (item.Contains(query, QueryComparison)) group = substring;
                else if (_options.HistoryMatch == HistoryMatch.Fuzzy && fuzzy.Count < maxCount && Subsequence(query, item)) group = fuzzy;
                else continue;
                // Only retain identities of actual hits, never every entry scanned on a miss.
                if (excluded?.Contains(item) == true || (seen != null && !seen.Add(item))) continue;
                group.Add(item);
                if (prefix.Count == maxCount) return prefix;
            }
        }
        if (substring.Count != 0) prefix.AddRange(substring.Take(maxCount - prefix.Count));
        if (fuzzy.Count != 0) prefix.AddRange(fuzzy.Take(maxCount - prefix.Count));
        return prefix;
    }
    private static bool Subsequence(string query, string item)
    {
        int i = 0;
        foreach (char c in item) if (char.ToUpperInvariant(c) == char.ToUpperInvariant(query[i]) && ++i == query.Length) return true;
        return false;
    }
    private void LoadAll()
    {
        if (_options.InheritPSReadLineHistory && !string.IsNullOrEmpty(_psReadLinePath))
            LoadFromPSReadLine(_psReadLinePath);
        LoadFromFile();
    }
    private void LoadFromPSReadLine(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            StringBuilder? multi = null;
            void Accept(string raw)
            {
                string text = LineBuffer.NormalizeNewlines(raw);
                if (_options.Rules.Classify(text, _options.HistoryMode) != HistoryDisposition.Skip) Remember(text);
            }
            foreach (string line in File.ReadLines(path, Encoding.UTF8))
            {
                if (line.EndsWith('`'))
                {
                    multi ??= new StringBuilder();
                    multi.Append(line, 0, line.Length - 1).Append('\n');
                }
                else if (multi is not null)
                {
                    multi.Append(line);
                    Accept(multi.ToString());
                    multi = null;
                }
                else
                {
                    Accept(line);
                }
            }
            if (multi is not null && multi.Length > 0)
                Accept(multi.ToString(0, multi.Length - 1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
