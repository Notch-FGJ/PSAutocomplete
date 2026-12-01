using System.Management.Automation;

namespace PSAutocomplete;

// Runs once for the final edit of an input batch. Only bounded, in-memory sources belong here.
internal sealed class FastCompletion(HistoryStore history, EditorOptions options, IReadOnlyDictionary<string,CliSpec>? specs = null)
{
    internal CompletionSnapshot Complete(CompletionRequest q, out NativePathHint? pathHint)
    {
        pathHint = null;
        var items = new List<CompletionItem>();
        var snap = new CompletionSnapshot(q.Revision, q.Text, q.Cursor, q.Cursor, 0, items);
        if (q.Text.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(q.Text)) return snap;
        if (options.SpecCompletion && specs != null) pathHint = SpecCompletion.Add(specs, q, items);
        if (!options.HistoryCompletion || q.Cursor != q.Text.Length) return snap;
        var matches = history.CompletionPrefixes(q.Text);
        if (matches.Count == 0) return snap;
        var older = snap with { Items = matches.Select(line => new CompletionItem(line, line, "History", CompletionResultType.History, new(0, q.Cursor))).ToArray() };
        return snap.Append(older, options.AutoAppendDirectorySeparator);
    }
}
