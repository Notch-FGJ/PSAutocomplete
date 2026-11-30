using System.Management.Automation;

namespace PSAutocomplete;

// Owned by the input thread. Navigation changes the preview, not the edit revision.
internal sealed class LineEditor(HistoryStore history)
{
    public LineBuffer Buffer { get; } = new();
    public MenuState Menu { get; } = new();
    public string? SubmittedLine { get; private set; }
    public bool Canceled { get; private set; }
    public bool Finished => SubmittedLine is not null;
    public bool AwaitingCompletion => _awaiting;

    private long _revision;
    private string? _origin;
    private int _originCursor;
    private bool _requestDue, _awaiting, _selectOnArrival;
    private char _packetDown, _highSurrogate;

    private string BaseText => _origin ?? Buffer.Text;
    private int BaseCursor => _origin is null ? Buffer.Cursor : _originCursor;

    private void Invalidate(bool request, bool select = false)
    {
        _revision++;
        _requestDue = _awaiting = request && Buffer.Length > 0;
        // Keep the visible grid steady during refresh, but make it display-only.
        // CurrentGrid checks its original revision before any selection.
        if (_awaiting && Menu.Mode == MenuMode.CompletionGrid) Menu.ClearSelection();
        else Menu.Hide();
        _selectOnArrival = select && _awaiting;
    }

    // Invalidate at each edit, but send only the final request for the OS input batch.
    public void FlushRequest(Action<string, int, long, bool> send)
    {
        if (!_requestDue || Finished)
            return;
        _requestDue = false;
        send(BaseText, BaseCursor, _revision, _selectOnArrival);
    }

    public bool Apply(CompletionSnapshot snap)
    {
        if (Finished || !_awaiting || !snap.Matches(_revision, BaseText, BaseCursor))
            return false;
        if (!snap.HasValidRange) snap = snap with { Items = [] };
        bool select = _selectOnArrival && Menu.Mode != MenuMode.HistoryList;
        _requestDue = _awaiting = _selectOnArrival = false;
        Menu.UpdateCompletions(snap, select);
        if (select && Menu.HasSelection)
            Preview();
        return true;
    }

    private bool CurrentGrid => Menu.Mode == MenuMode.CompletionGrid &&
        Menu.Completions is { } snap && snap.Matches(_revision, BaseText, BaseCursor);

    private void Preview()
    {
        if (!Menu.HasSelection || (Menu.Mode == MenuMode.CompletionGrid && !CurrentGrid))
            return;
        if (_origin is null)
        {
            _origin = Buffer.Text;
            _originCursor = Buffer.Cursor;
        }
        if (Menu.GetSelectedHistory() is { } entry)
            Buffer.SetText(entry);
        else if (Menu.GetSelectedCompletion() is { } item && Menu.Completions is { } snap)
        {
            string text = item.CompletionText;
            if (item.ResultType == CompletionResultType.ProviderContainer && !text.EndsWith('\\') &&
                !text.EndsWith('/') && !text.EndsWith('\'') && !text.EndsWith('"'))
                text += "\\";
            Buffer.SetText(_origin, _originCursor);
            Buffer.ReplaceRange(snap.ReplacementIndex, snap.ReplacementLength, text);
        }
    }

    private void UndoPreview()
    {
        if (_origin is not null)
            Buffer.SetText(_origin, _originCursor);
        _origin = null;
        Menu.ClearSelection();
    }

    private void Confirm()
    {
        if (Menu.Mode == MenuMode.CompletionGrid && !CurrentGrid)
            UndoPreview();
        _origin = null; // The current preview is now the edited text, never a submission.
        Invalidate(request: true);
    }

    private void ToggleHistory()
    {
        UndoPreview();
        _selectOnArrival = false;
        if (Menu.Mode == MenuMode.HistoryList)
        {
            if (!Menu.RestoreCompletionPreview(_revision, Buffer.Text, Buffer.Cursor) && !_awaiting)
                Invalidate(request: true);
        }
        else
        {
            Menu.EnterHistory(history.Search(Buffer.Text));
            Preview();
        }
    }

    private void SelectFirst(bool tab)
    {
        if (CurrentGrid && Menu.EnterCompletionSelection())
        {
            Preview();
            if (tab && Menu.CurrentItemCount == 1)
                Confirm();
        }
        else if (Buffer.Length > 0)
            Invalidate(request: true, select: true);
    }

    // An edit takes over the preview even if already at the edge of the buffer.
    private void Edit(Func<bool> change, bool motion = false)
    {
        bool detached = _origin is not null || Menu.Mode == MenuMode.HistoryList;
        bool refresh = !motion || Menu.Mode == MenuMode.CompletionGrid || _awaiting;
        _origin = null;
        if (change() || detached)
            Invalidate(refresh);
    }

    private void Insert(char ch)
    {
        if (char.IsHighSurrogate(ch)) { _highSurrogate = ch; return; }
        if (char.IsLowSurrogate(ch) && _highSurrogate == '\0') return;
        string text = char.IsLowSurrogate(ch) ? string.Concat(_highSurrogate, ch) : ch.ToString();
        _highSurrogate = '\0';
        _origin = null;
        Buffer.Insert(text);
        Invalidate(request: true);
    }

    // Return unconsumed repeats only when the key ended this prompt.
    public bool HandleKey(KeyEventRecord key, out ushort remaining)
    {
        remaining = 0;
        if (Finished) return false;
        char ch = key.UnicodeChar;
        if (key.bKeyDown == 0)
        {
            // ConPTY sends adjacent anonymous down/up pairs for committed UTF-16 units.
            // An unpaired, character-bearing anonymous release is still text.
            bool releaseOnly = key.wVirtualKeyCode == 0 && ch >= ' ' && _packetDown != ch;
            _packetDown = '\0';
            if (!releaseOnly) return false;
        }
        else
            _packetDown = key.wVirtualKeyCode == 0 ? ch : '\0';

        if (key.wVirtualKeyCode is 0x10 or 0x11 or 0x12 or 0x14 or 0x90 or 0x91)
            return false;
        int count = Math.Max(1, (int)key.wRepeatCount);
        for (int i = 0; i < count; i++)
        {
            Dispatch(key);
            if (Finished) { remaining = (ushort)(count - i - 1); break; }
        }
        return true;
    }

    private void Dispatch(KeyEventRecord key)
    {
        ushort vk = key.wVirtualKeyCode;
        if (char.IsControl(key.UnicodeChar) || key.Ctrl || key.Alt)
            _highSurrogate = '\0';
        if (key.IsCtrl('C')) { Canceled = true; Buffer.Clear(); SubmittedLine = ""; return; }
        if (key.IsCtrl('D') && Buffer.Length == 0) { SubmittedLine = "exit"; return; }
        if (key.IsCtrl('R')) { ToggleHistory(); return; }
        if (key.IsCtrl('W')) { Edit(Buffer.DeleteWordBackward); return; }
        if (key.IsCtrl('U')) { Edit(Buffer.DeleteToStart); return; }
        if (key.IsCtrl('K')) { Edit(Buffer.DeleteToEnd); return; }
        if (key.IsCtrl('A')) vk = 0x24;
        if (key.IsCtrl('E')) vk = 0x23;

        switch (vk)
        {
            case 0x0D: // Enter
                if (Menu.HasSelection) Confirm(); else SubmittedLine = Buffer.Text;
                break;
            case 0x09: // Tab
                if (Menu.HasSelection) Confirm();
                else
                {
                    if (Menu.Mode == MenuMode.HistoryList) ToggleHistory();
                    SelectFirst(tab: true);
                }
                break;
            case 0x1B: // Escape
                if (Menu.Mode == MenuMode.HistoryList) ToggleHistory();
                else if (Menu.HasSelection) UndoPreview();
                else if (Menu.Mode != MenuMode.Hidden || _awaiting) Invalidate(request: false);
                else { Buffer.Clear(); Invalidate(request: false); }
                break;
            case 0x28: // Down
                if (Menu.Mode == MenuMode.HistoryList || Menu.HasSelection)
                {
                    if (Menu.MoveDown()) Preview();
                }
                else SelectFirst(tab: false);
                break;
            case 0x26: // Up
                if (Menu.HasSelection)
                {
                    if (Menu.MoveUp()) Preview();
                    else if (Menu.Mode == MenuMode.HistoryList) ToggleHistory();
                    else UndoPreview();
                }
                else ToggleHistory();
                break;
            case 0x25: // Left
            case 0x27: // Right
                bool left = vk == 0x25;
                if (!key.Ctrl && CurrentGrid && Menu.HasSelection)
                {
                    if (left ? Menu.MoveLeft() : Menu.MoveRight()) Preview();
                }
                else if (key.Ctrl) Edit(left ? Buffer.MoveWordLeft : Buffer.MoveWordRight, motion: true);
                else Edit(left ? Buffer.MoveLeft : Buffer.MoveRight, motion: true);
                break;
            case 0x24: // Home
            case 0x23: // End
                Edit(() => { int old = Buffer.Cursor; if (vk == 0x24) Buffer.MoveHome(); else Buffer.MoveEnd(); return old != Buffer.Cursor; }, motion: true);
                break;
            case 0x08: Edit(Buffer.Backspace); break;
            case 0x2E: Edit(Buffer.Delete); break;
            default:
                if (!key.Ctrl && !key.Alt && key.UnicodeChar >= ' ')
                    Insert(key.UnicodeChar);
                break;
        }
    }
}
