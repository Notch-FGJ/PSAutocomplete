using System.Text;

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
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt");
    }

    public void Add(string command)
    {
        string trimmed = command.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return;

        lock (_lock)
        {
            if (_entries.Count == 0 || !string.Equals(_entries[^1], trimmed, StringComparison.Ordinal))
                _entries.Add(trimmed);

            try
            {
                string? dir = Path.GetDirectoryName(_historyPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string encoded = trimmed.Replace("\r\n", "\n").Replace("\n", "`\n");
                File.AppendAllText(_historyPath, encoded + Environment.NewLine, new UTF8Encoding(false));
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
            var sb = new StringBuilder();
            foreach (string rawLine in File.ReadLines(_historyPath, Encoding.UTF8))
            {
                if (rawLine.EndsWith('`'))
                {
                    sb.Append(rawLine.AsSpan(0, rawLine.Length - 1));
                    sb.Append('\n');
                    continue;
                }

                string full = sb.Length > 0 ? sb.Append(rawLine).ToString() : rawLine;
                sb.Clear();

                string cleaned = full.Replace("\r", string.Empty).Replace('\n', ' ').Trim();
                if (!string.IsNullOrEmpty(cleaned))
                    _entries.Add(cleaned);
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
