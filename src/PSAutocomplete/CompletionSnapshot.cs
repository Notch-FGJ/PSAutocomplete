using System.Management.Automation;

namespace PSAutocomplete;

internal readonly record struct EditRange(int Start, int Length)
{
    internal bool Valid(string input) => Start >= 0 && Start <= input.Length && Length >= 0 && Length <= input.Length - Start
        && !SplitsPair(input, Start) && !SplitsPair(input, Start + Length);
    private static bool SplitsPair(string s, int i) => i > 0 && i < s.Length && char.IsSurrogatePair(s[i-1], s[i]);
}

internal sealed record CompletionItem(string CompletionText, string ListItemText, string ToolTip, CompletionResultType ResultType,
                                      EditRange? Range = null)
{
    internal static CompletionItem FromNative(CompletionResult match, EditRange? range = null) => new(
        match.CompletionText,
        TextWidth.WithoutSgr(string.IsNullOrEmpty(match.ListItemText) ? match.CompletionText : match.ListItemText),
        TextWidth.WithoutSgr(match.ToolTip ?? string.Empty), match.ResultType, range);

    internal (string Text, int Caret) Insertion(bool appendSeparator)
    {
        string value = LineBuffer.NormalizeNewlines(CompletionText);
        int end = value.Length;
        if (!appendSeparator || ResultType != CompletionResultType.ProviderContainer || end == 0) return (value, end);
        if (value[^1] is '\'' or '"')
        {
            // CompleteInput can include the invocation operator when the path is the command.
            int open = value.StartsWith("& ", StringComparison.Ordinal) ? 2 : 0;
            if (end <= open + 1 || value[open] != value[^1]) return (value, end);
            end--; // Keep the command balanced; subsequent typing/completion belongs inside the quote.
        }
        if (value[end-1] is '\\' or '/') return (value, end);
        return (value.Insert(end, "\\"), end + 1);
    }

    internal bool ShouldAppendSpace(string inserted, int caret) =>
        caret == inserted.Length && inserted.Length > 0
        && ResultType is CompletionResultType.Command or CompletionResultType.ParameterName or CompletionResultType.ParameterValue or CompletionResultType.Text
        && inserted[^1] is not (' ' or '\t' or '\n' or '=' or ':' or '\\' or '/' or '.' or ',' or ';' or '(' or '{' or '[');
}

internal sealed record CompletionSnapshot(long Revision, string InputText, int Cursor, int ReplacementIndex,
                                          int ReplacementLength, IReadOnlyList<CompletionItem> Items)
{
    public bool Matches(long revision, string text, int cursor) => Revision == revision && Cursor == cursor
        && string.Equals(InputText, text, StringComparison.Ordinal);
    internal EditRange RangeOf(CompletionItem i) => i.Range ?? new EditRange(ReplacementIndex, ReplacementLength);
    internal CompletionSnapshot Validated() => Items.All(i => RangeOf(i).Valid(InputText)) ? this
        : this with { Items = Items.Where(i => RangeOf(i).Valid(InputText)).ToArray() };

    // Equal list labels can make different edits. Strip only the unchanged leading characters:
    // compare the remaining splice AND the resulting caret (which may be inside a closing quote).
    internal (int, int, string, int) EditKey(CompletionItem item, bool appendSeparator)
    {
        var (start, length) = RangeOf(item);
        var (value, caret) = item.Insertion(appendSeparator);
        int n = InputText.AsSpan(start, length).CommonPrefixLength(value.AsSpan());
        return (start + n, length - n, value[n..], start + caret);
    }

    // Caller has checked the generation. Keep the fast prefix in exactly the same slots, including
    // its edit ranges. Navigation, scroll position, preview origin and selected value survive native arrival.
    internal CompletionSnapshot Append(CompletionSnapshot native, bool appendSeparator)
    {
        if (Items.Count == 0) return native;
        if (native.Items.Count == 0) return this;
        var seen = new HashSet<(int, int, string, int)>();
        var merged = new List<CompletionItem>(Items.Count + native.Items.Count);
        foreach (var i in Items) { seen.Add(EditKey(i, appendSeparator)); merged.Add(i); }
        foreach (var i in native.Items)
            if (seen.Add(native.EditKey(i, appendSeparator))) merged.Add(i with { Range = native.RangeOf(i) });
        return this with { Items = merged };
    }
}

internal readonly record struct CompletionRequest(string Text, int Cursor, long Revision, bool AllowEmpty = false, NativePathHint? PathHint = null);

// Optional diagnostic observer. Visible means a selectable row was actually written to this console,
// not merely produced; NativeReady is measured at the host publication, before the input thread wakes.
internal interface ICompletionObserver
{
    void Edited(long revision, string text, int cursor);
    void Computed(long revision, double milliseconds);
    void Visible(long revision);
    void NativeReady(long revision);
}
