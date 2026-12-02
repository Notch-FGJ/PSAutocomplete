using System.Globalization;
using System.Management.Automation;

namespace PSAutocomplete;

// Display metadata for an immutable snapshot. Never changes edits, selection slots or the preview origin.
internal sealed class CompletionGridView
{
    internal CompletionSnapshot Snapshot { get; }
    internal IReadOnlySet<string>? HistoryLines { get; }
    internal int PreferredWidth { get; }
    private readonly int _sharedPrefix;
    private readonly bool _ascii;

    // Native providers may also return History, including token edits or custom display labels.
    // Only a displayed whole-command edit represents the same row as a stored history entry.
    private string? HistoryLine(CompletionItem item) => item.ResultType == CompletionResultType.History &&
        Snapshot.RangeOf(item) == new EditRange(0, Snapshot.InputText.Length) && item.ListItemText == item.CompletionText
        ? LineBuffer.NormalizeNewlines(item.CompletionText) : null;

    internal CompletionGridView(CompletionSnapshot snapshot, bool ascii)
    {
        Snapshot = snapshot;
        _ascii = ascii;
        HashSet<string>? history = null;
        string? first = null;
        int common = 0, regularCount = 0, regularWidth = 0, historyWidth = 0;
        foreach (var item in snapshot.Items)
        {
            if (HistoryLine(item) is { } line)
            {
                history ??= new(StringComparer.Ordinal);
                if (!history.Add(line)) continue;
                if (first == null) { first = line; common = line.Length; }
                else common = first.AsSpan(0, common).CommonPrefixLength(line);
                if (regularCount == 0 && history.Count <= 80)
                    historyWidth = Math.Max(historyWidth, TextWidth.GetDisplayWidth(TextWidth.SingleLine(line, ascii)));
            }
            else if (regularCount++ < 80)
                regularWidth = Math.Max(regularWidth, TextWidth.GetDisplayWidth(TextWidth.SingleLine(item.ListItemText, ascii)));
        }
        HistoryLines = history;
        PreferredWidth = regularCount != 0 ? regularWidth : historyWidth;
        _sharedPrefix = history?.Count == 1 ? TypedPrefix(first!) : common;
    }

    private int TypedPrefix(string line) => line.StartsWith(Snapshot.InputText, StringComparison.OrdinalIgnoreCase) ? Snapshot.InputText.Length : 0;

    internal string Label(CompletionItem item, int width)
    {
        string displayLabel = TextWidth.SingleLine(item.ListItemText, _ascii);
        string dots = _ascii ? "..." : "…";
        if (_sharedPrefix > 0 && HistoryLine(item) is { } line && TextWidth.GetDisplayWidth(displayLabel) > width)
        {
            int cut = _sharedPrefix < line.Length ? _sharedPrefix : TypedPrefix(line);
            if (cut > 0 && cut < line.Length)
            {
                // Keep a short word stem (notably '--') when the first difference will still fit.
                int word = cut;
                while (word > 0 && !char.IsWhiteSpace(line[word-1])) word--;
                if (TextWidth.GetDisplayWidth(line.AsSpan(word, cut-word)) <= width / 3) cut = word;
                if (cut > 0 && (!char.IsAscii(line[cut-1]) || !char.IsAscii(line[cut])))
                {
                    var starts = StringInfo.ParseCombiningCharacters(line);
                    int i = Array.BinarySearch(starts, cut);
                    if (i < 0) cut = starts[~i-1];
                }
                if (cut > 0)
                    return (_ascii ? "<" : "…") + TextWidth.Truncate(TextWidth.SingleLine(line[cut..], _ascii), width - 1, dots);
            }
        }
        return TextWidth.Truncate(displayLabel, width, dots);
    }

    // Used ONLY to draw the lower, read-only grid. The active snapshot is never filtered.
    internal CompletionSnapshot? ExceptHistory(IReadOnlyList<string> active)
    {
        if (HistoryLines == null || !HistoryLines.Overlaps(active)) return Snapshot;
        var excluded = new HashSet<string>(active, StringComparer.Ordinal);
        var items = Snapshot.Items.Where(i => HistoryLine(i) is not { } line || !excluded.Contains(line)).ToArray();
        return items.Length == 0 ? null : Snapshot with { Items = items };
    }
}
