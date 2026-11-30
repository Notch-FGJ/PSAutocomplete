namespace PSAutocomplete;

// Navigation and transient menu previews are not text edits. Adjacent typed
// non-whitespace characters form one undo unit; a paste is always one unit.
internal sealed class EditJournal
{
    private readonly List<EditPoint> _undo = [], _redo = [];
    private bool _typing;
    public void BreakTyping() => _typing = false;

    public void Record(EditPoint before, bool typing = false)
    {
        if (!typing || !_typing) Push(_undo, before);
        _typing = typing;
        _redo.Clear();
    }
    public bool Restore(LineBuffer buffer, bool redo)
    {
        _typing = false;
        var from = redo ? _redo : _undo;
        if (from.Count == 0) return false;
        Push(redo ? _undo : _redo, buffer.Capture());
        buffer.Restore(from[^1]); from.RemoveAt(from.Count - 1);
        return true;
    }
    private static void Push(List<EditPoint> stack, EditPoint value)
    {
        if (stack.Count > 0 && stack[^1] == value) return;
        stack.Add(value);
        int keep = stack.Count - 1;
        long chars = value.Text.Length;
        while (keep > 0 && stack.Count - keep < 100 && (chars += stack[keep - 1].Text.Length) <= 1_048_576) keep--;
        if (keep > 0) stack.RemoveRange(0, keep);
    }
}
