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

    // One JSON string per line preserves whitespace and literal backticks. The
    // single-line editor never offers a flattened version of a multiline command.
    private static bool CanRecall(string? text) => !string.IsNullOrWhiteSpace(text) && !text.Contains('\r') && !text.Contains('\n');

    public void Add(string command)
    {
        if (!CanRecall(command)) return;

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

    public List<string> Search(string query, int maxCount = 80)
    {
        string needle = query.Trim();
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
                    if (CanRecall(entry)) _entries.Add(entry!);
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
