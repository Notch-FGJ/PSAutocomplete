using System.Text;
using System.Text.Json;

namespace PSAutocomplete;

internal sealed class HistoryStore
{
    private readonly string _historyPath;
    private readonly List<string> _entries = [];
    private readonly object _lock = new();

    public HistoryStore(string? historyPath = null)
    {
        _historyPath = string.IsNullOrWhiteSpace(historyPath) ? GetDefaultHistoryPath() : historyPath;
        LoadFromFile();
    }

    public static string GetDefaultHistoryPath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "PSAutocomplete", "history.jsonl");
    }

    // JSONL separates commands, not logical lines. LF is the editor's newline.
    public void Add(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        command = LineBuffer.NormalizeNewlines(command);

        lock (_lock)
        {
            if (_entries.Count > 0 && string.Equals(_entries[^1], command, StringComparison.Ordinal)) return;
            _entries.Add(command);
            if (_entries.Count > 5000) _entries.RemoveAt(0);

            try
            {
                string? dir = Path.GetDirectoryName(_historyPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.AppendAllText(_historyPath, JsonSerializer.Serialize(command) + Environment.NewLine);
            }
            catch
            {
                // Keep interactive shell usable even if the history file is locked.
            }
        }
    }

    // Arrow recall walks the whole retained history, not the capped, case-insensitive panel.
    public IReadOnlyList<string> RecallNewestFirst()
    {
        lock (_lock)
        {
            var items = new List<string>(_entries.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = _entries.Count - 1; i >= 0; i--)
                if (seen.Add(_entries[i])) items.Add(_entries[i]);
            return items;
        }
    }

    public List<string> Search(string query, int maxCount = 80)
    {
        string needle = query; // Spaces and line breaks typed into a live filter are significant.
        var prefixMatches = new List<string>();
        var substringMatches = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                string item = _entries[i];
                if (!seen.Add(item))
                    continue;

                if (string.IsNullOrEmpty(needle))
                {
                    prefixMatches.Add(item);
                    if (prefixMatches.Count >= maxCount)
                        break;
                    continue;
                }

                if (item.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
                {
                    prefixMatches.Add(item);
                }
                else if (item.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    substringMatches.Add(item);
                }

                if (prefixMatches.Count + substringMatches.Count >= maxCount * 2)
                    break;
            }
        }

        var result = new List<string>(Math.Min(maxCount, prefixMatches.Count + substringMatches.Count));
        result.AddRange(prefixMatches.Take(maxCount));
        if (result.Count < maxCount)
            result.AddRange(substringMatches.Take(maxCount - result.Count));
        return result;
    }

    private void LoadFromFile()
    {
        if (!File.Exists(_historyPath))
            return;

        try
        {
            foreach (string line in File.ReadLines(_historyPath, Encoding.UTF8))
            {
                try
                {
                    string? entry = JsonSerializer.Deserialize<string>(line);
                    if (!string.IsNullOrWhiteSpace(entry)) _entries.Add(LineBuffer.NormalizeNewlines(entry));
                }
                catch (JsonException) { } // Skip a malformed record, not the remainder of the file.
            }

            if (_entries.Count > 5000)
                _entries.RemoveRange(0, _entries.Count - 5000);
        }
        catch
        {
            // Ignore corrupted/inaccessible history file on startup.
        }
    }
}
