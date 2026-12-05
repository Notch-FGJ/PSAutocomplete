using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Language;

namespace PSAutocomplete;

// Owned by the input thread. Navigation changes the preview, not the edit revision.
internal sealed class LineEditor(HistoryStore history, ITextClipboard? clipboard = null, EditorOptions? options = null,
                                 FastCompletion? fast = null, ICompletionObserver? observer = null)
{
    public LineBuffer Buffer { get; } = new();
    public MenuState Menu { get; } = new();
    public string? SubmittedLine { get; private set; }
    public bool Canceled { get; private set; }
    public bool Finished => SubmittedLine is not null;
    public bool AwaitingCompletion => _awaiting;
    internal bool TakeClearScreenRequest() { bool r = _clearScreenRequested; _clearScreenRequested = false; return r; }

    private readonly EditorOptions _options = options ?? new();
    internal string FilterText => BaseText;
    internal bool ShowSecondaryHistory { get; private set; }
    private long _revision;
    private readonly EditJournal _journal = new();
    private EditPoint? _origin;
    private IReadOnlyList<string>? _recall;
    private int _recallIndex;
    private int? _goalColumn;
    private enum Pick { None, First, Last }
    private bool _requestDue, _awaiting, _clearScreenRequested, _suppressInline;
    private long _inlineCacheRev = -1;
    private string? _inlineCache;
    private Pick _pickOnArrival;
    private char _packetDown, _highSurrogate;

    private string BaseText => _origin?.Text ?? Buffer.Text;
    private int BaseCursor => _origin?.Cursor ?? Buffer.Cursor;

    internal string? InlineSuggestion
    {
        get
        {
            if (_options.InlinePrediction != InlinePrediction.History || _suppressInline || _origin.HasValue || Menu.HasSelection
                || Menu.Mode == MenuMode.HistoryList || _recall is not null || Buffer.HasSelection
                || Buffer.Length == 0 || Buffer.Cursor != Buffer.Length)
                return null;
            if (_inlineCacheRev != _revision)
            {
                _inlineCacheRev = _revision;
                _inlineCache = history.FindInlinePrediction(Buffer.Text);
            }
            return _inlineCache;
        }
    }

    private void Invalidate(bool request)
    {
        _revision++;
        if (request) observer?.Edited(_revision, Buffer.Text, Buffer.Cursor);
        ShowSecondaryHistory = request && Buffer.Length > 0;
        _requestDue = _awaiting = request && Buffer.Length > 0;
        // Keep the visible grid steady during refresh, but make it display-only.
        // CurrentGrid checks its original revision before any selection.
        if (_awaiting && Menu.Mode == MenuMode.CompletionGrid) Menu.ClearSelection();
        else Menu.Hide();
        _pickOnArrival = Pick.None;
    }

    // Invalidate at each edit, but send only the final request for the OS input batch.
    public void FlushRequest(Action<CompletionRequest> send)
    {
        if (!_requestDue || Finished) return;
        _requestDue = false;
        var q = new CompletionRequest(BaseText, BaseCursor, _revision, _pickOnArrival != Pick.None);
        long start = observer is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        NativePathHint? pathHint = null;
        var first = fast?.Complete(q, out pathHint);
        observer?.Computed(_revision, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        _awaiting = _options.NativeCompletion && (q.AllowEmpty || !string.IsNullOrWhiteSpace(q.Text));
        if (_awaiting) send(q with { PathHint = pathHint });
        if (first is { Items.Count: > 0 } || !_awaiting)
            Publish(first ?? new(q.Revision, q.Text, q.Cursor, q.Cursor, 0, []), false);
    }

    public bool Apply(CompletionSnapshot snap)
    {
        if (Finished || !_awaiting || !snap.Matches(_revision, BaseText, BaseCursor)) return false;
        snap = snap.Validated();
        var first = Menu.Completions;
        bool append = first is { Items.Count: > 0 } && first.Matches(_revision, BaseText, BaseCursor);
        _requestDue = _awaiting = false;
        Publish(append ? first!.Append(snap, _options.AutoAppendDirectorySeparator) : snap, append);
        return true;
    }

    private void Publish(CompletionSnapshot snap, bool keepSelection)
    {
        var pick = _pickOnArrival;
        _pickOnArrival = Pick.None;
        Menu.UpdateCompletions(snap, keepSelection);
        if (pick != Pick.None && CurrentGrid && Menu.PickCompletion(pick == Pick.Last)) Preview();
    }

    internal void GridWritten()
    {
        if (CurrentGrid) observer?.Visible(_revision);
    }

    private bool CurrentGrid => Menu.Mode == MenuMode.CompletionGrid &&
        Menu.Completions is { } snap && snap.Matches(_revision, BaseText, BaseCursor);

    private void Preview(bool confirm = false)
    {
        if (!_options.LiveInsertOnNavigate && !confirm) return;
        if (!Menu.HasSelection || (Menu.Mode == MenuMode.CompletionGrid && !CurrentGrid))
            return;
        _origin ??= Buffer.Capture();
        _journal.BreakTyping();
        if (Menu.GetSelectedHistory() is { } entry)
            Buffer.SetText(entry);
        else if (Menu.GetSelectedCompletion() is { } item && Menu.Completions is { } snap)
        {
            var range = snap.RangeOf(item);
            Buffer.Restore(_origin.Value);
            var (text, caret) = item.Insertion(_options.AutoAppendDirectorySeparator);
            Buffer.ReplaceRange(range.Start, range.Length, text, caret);
        }
    }

    private void UndoPreview()
    {
        if (_origin is { } state) Buffer.Restore(state);
        _origin = null;
        Menu.ClearSelection();
    }

    private void Confirm(bool enter = false)
    {
        if (!Menu.HasSelection || (Menu.Mode == MenuMode.CompletionGrid && !CurrentGrid)) { UndoPreview(); return; }
        var item = Menu.Mode == MenuMode.CompletionGrid ? Menu.GetSelectedCompletion() : null;
        bool execute = enter && (_options.EnterBehaviorWhenSelected == EnterBehavior.ConfirmAndExecute ||
            (_options.EnterBehaviorWhenSelected == EnterBehavior.ExecuteHistoryOnly && (Menu.Mode == MenuMode.HistoryList || item?.ResultType == CompletionResultType.History)));
        if (!_options.LiveInsertOnNavigate) Preview(confirm: true);
        if (!execute && _options.AutoAppendSpace && item is not null)
        {
            var (inserted, caret) = item.Insertion(_options.AutoAppendDirectorySeparator);
            if (item.ShouldAppendSpace(inserted, caret))
            {
                if (Buffer.Cursor < Buffer.Length && Buffer.Text[Buffer.Cursor] == ' ')
                    Buffer.MoveRight();
                else if (Buffer.Cursor == Buffer.Length || !char.IsWhiteSpace(Buffer.Text[Buffer.Cursor]))
                    Buffer.Insert(" ");
            }
        }
        if (_origin is { } state && state.Text != Buffer.Text) _journal.Record(state);
        _origin = null;
        _suppressInline = false;
        if (execute) { SubmittedLine = Buffer.Text; return; }
        Invalidate(request: true);
    }

    private void ToggleHistory()
    {
        UndoPreview();
        _pickOnArrival = Pick.None;
        if (Menu.Mode == MenuMode.HistoryList)
        {
            if (!Menu.RestoreCompletionPreview(_revision, Buffer.Text, Buffer.Cursor) && !_awaiting)
                Invalidate(request: true);
        }
        else
        {
            Buffer.ClearSelection();
            if (Menu.Completions is { } cached && !cached.Matches(_revision, Buffer.Text, Buffer.Cursor)) Menu.ForgetCompletions();
            Menu.ShowHistory(history.Search(Buffer.Text));
        }
    }

    private void StepRecall(bool older)
    {
        if (_recall is null)
        {
            if (!older) return;
            var entries = history.RecallNewestFirst();
            if (entries.Count == 0) return;
            _recall = entries;
            _recallIndex = -1; // The original empty prompt is one step past the newest item.
        }
        int next = Math.Clamp(_recallIndex + (older ? 1 : -1), -1, _recall.Count - 1);
        if (next == _recallIndex) return;
        _recallIndex = next;
        Buffer.SetText(next < 0 ? "" : _recall[next]);
        if (next < 0) _recall = null;
        _goalColumn = null;
        Invalidate(request: false);
    }

    private void TextEdited()
    {
        _recall = null; // Includes bracketed paste, which arrives without a Dispatch key.
        _suppressInline = false;
        if (Buffer.Length == 0) { Invalidate(request: false); return; }
        if (Menu.Mode != MenuMode.HistoryList) { Invalidate(request: true); return; }
        _revision++;
        _requestDue = _awaiting = false;
        _pickOnArrival = Pick.None;
        Menu.ForgetCompletions();
        Menu.ShowHistory(history.Search(Buffer.Text));
    }

    private bool AcceptInlineSuggestion(bool wordOnly)
    {
        if (InlineSuggestion is not { Length: > 0 } ghost) return false;
        string take = wordOnly ? ghost[..NextSuggestionWordLength(ghost)] : ghost;
        Change(() => { Buffer.Insert(take); return true; });
        return true;
    }

    private static int NextSuggestionWordLength(string ghost)
    {
        int i = 0;
        while (i < ghost.Length && IsSuggestionBreak(ghost[i]))
            i += Math.Max(1, StringInfo.GetNextTextElementLength(ghost, i));
        while (i < ghost.Length && !IsSuggestionBreak(ghost[i]))
            i += Math.Max(1, StringInfo.GetNextTextElementLength(ghost, i));
        return i == 0 ? ghost.Length : i;
    }

    private static bool IsSuggestionBreak(char c) => char.IsWhiteSpace(c) || c is '\\' or '/' or ';' or '|';

    private static bool IsIncompleteInput(string text)
    {
        if (text.Length is 0 or > 65536 || string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            Parser.ParseInput(text, out _, out ParseError[] errors);
            return errors.Any(e => e.IncompleteInput);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private void SelectCompletion(bool previous = false, bool confirmSingle = false)
    {
        if (Menu.Mode == MenuMode.HistoryList && previous)
        {
            if (Menu.PickPrevious()) Preview();
        }
        else if (CurrentGrid && Menu.PickCompletion(previous))
        {
            Preview();
            if (confirmSingle && Menu.CurrentItemCount == 1) Confirm();
        }
        else if (Buffer.Length > 0)
        {
            // Navigation is intent, not an edit. Reuse this revision's unsent OR in-flight request.
            if (!_awaiting) Invalidate(request: true);
            _pickOnArrival = previous ? Pick.Last : Pick.First;
        }
    }

    private void Change(Func<bool> change, bool typing = false)
    {
        var before = _origin ?? Buffer.Capture();
        bool takeover = _origin.HasValue;
        _origin = null;
        _goalColumn = null;
        if (!change() && !takeover) return;
        if (Buffer.Text != before.Text)
            _journal.Record(before, typing && !takeover && before.Anchor is null);
        TextEdited();
    }

    private void Move(Func<bool> move, bool extend = false, bool? collapseLeft = null)
    {
        bool historyOpen = Menu.Mode == MenuMode.HistoryList;
        bool hadSelection = Buffer.HasSelection;
        var before = _origin;
        _origin = null;
        bool moved;
        if (!extend && hadSelection && collapseLeft.HasValue)
        {
            Buffer.CollapseSelection(collapseLeft.Value);
            moved = true;
        }
        else
        {
            if (extend) Buffer.StartSelection(); else Buffer.ClearSelection();
            moved = move();
        }
        if (before is { } state && state.Text != Buffer.Text) _journal.Record(state);
        if (moved || historyOpen || before.HasValue || hadSelection)
            Invalidate(historyOpen || Menu.Mode == MenuMode.CompletionGrid || _awaiting);
    }

    private void Insert(char ch)
    {
        if (char.IsHighSurrogate(ch)) { _highSurrogate = ch; return; }
        if (char.IsLowSurrogate(ch) && _highSurrogate == '\0') return;
        string text = char.IsLowSurrogate(ch) ? string.Concat(_highSurrogate, ch) : ch.ToString();
        _highSurrogate = '\0';
        Change(() => { Buffer.Insert(text); return true; }, typing: !char.IsWhiteSpace(ch));
    }

    internal readonly record struct PasteTarget(EditPoint Visible, EditPoint? Origin, bool History);
    internal PasteTarget CapturePasteTarget() => new(Buffer.Capture(), _origin, Menu.Mode == MenuMode.HistoryList);

    internal void Paste(string? text, PasteTarget? beforeEscape = null)
    {
        _journal.BreakTyping();
        _highSurrogate = '\0';
        if (string.IsNullOrEmpty(text)) return;
        text = LineBuffer.NormalizeNewlines(text);
        if (text.Any(c => char.IsControl(c) && c != '\t' && c != '\n'))
            text = string.Concat(text.Where(c => !char.IsControl(c) || c is '\t' or '\n'));
        if (text.Length == 0) return;
        if (beforeEscape is { } target)
        {
            Buffer.Restore(target.Visible); _origin = target.Origin;
            if (target.History) Menu.ShowHistory([]); else Menu.Hide();
        }
        Change(() => { Buffer.Insert(text); return true; });
    }

    private void UndoRedo(bool redo)
    {
        if (_origin.HasValue) { UndoPreview(); return; }
        if (_journal.Restore(Buffer, redo)) TextEdited();
    }

    internal bool VtEscapeMayEndLine => _options.Bindings.Resolve(new KeyEventRecord { bKeyDown=1, wVirtualKeyCode=27, UnicodeChar='\x1b' }).MayEndLine;
    internal bool TryVtAltBinding(char ch, out KeyEventRecord key) => _options.Bindings.TryVtAlt(ch, out key);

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
        key = _options.Bindings.Resolve(key);
        ushort vk = key.wVirtualKeyCode;
        bool ctrl = key.Ctrl && !key.Alt, shift = key.Shift;
        // Resolve explicit KeyMap bindings first. Unbound modifiers must not fall through
        // to submit/confirm/navigation. Ctrl+Enter reported as LF is the Ctrl+J newline alias.
        if ((vk == 0x0D && (key.Alt || (ctrl && (shift || key.UnicodeChar != '\n')))) ||
            (vk is 0x09 or 0x1B or 0x26 or 0x28 && (key.Ctrl || key.Alt)) ||
            (vk is 0x21 or 0x22 && (key.Ctrl || key.Alt || shift)) ||
            (vk == 0x08 && key.Alt && (key.Ctrl || shift)) ||
            (vk is 0x23 or 0x24 or 0x25 or 0x27 or 0x2E && key.Alt)) return;
        if (vk is not (0x26 or 0x28)) _goalColumn = null;
        if (char.IsControl(key.UnicodeChar) || key.Ctrl || key.Alt)
        {
            _highSurrogate = '\0';
            _journal.BreakTyping();
        }
        if (vk is 0x26 or 0x28 && !shift && !key.Ctrl && !key.Alt && Menu.Mode == MenuMode.Hidden &&
            (_recall is not null || Buffer.Length == 0))
        {
            StepRecall(older: vk == 0x26);
            return;
        }
        if (_recall is not null)
        {
            _recall = null; // Other keys operate on the displayed command as ordinary text.
            if (vk == 0x1B || key.IsCtrl('Z')) { Buffer.Clear(); Invalidate(request: false); return; }
        }
        if (key.IsCtrl('C'))
        {
            if (Buffer.HasSelection)
            {
                if (clipboard?.Write(Buffer.SelectedText) == true) Buffer.ClearSelection();
            }
            else { Canceled = true; Buffer.Clear(); SubmittedLine = ""; }
            return;
        }
        if (key.IsCtrl('X'))
        {
            if (Buffer.HasSelection && clipboard?.Write(Buffer.SelectedText) == true) Change(Buffer.DeleteSelection);
            return;
        }
        if (key.IsCtrl('V')) { Paste(clipboard?.Read()); return; }
        if (key.IsCtrl('Z') || key.IsCtrl('Y')) { UndoRedo(key.IsCtrl('Y')); return; }
        if (key.IsCtrl('D') && Buffer.Length == 0) { SubmittedLine = "exit"; return; }
        if (key.IsCtrl('L')) { _clearScreenRequested = true; return; }
        if (key.IsCtrl('R')) { ToggleHistory(); return; }
        if (key.IsCtrl('W')) { Change(Buffer.DeleteWordBackward); return; }
        if (key.IsCtrl('U')) { Change(Buffer.DeleteToStart); return; }
        if (key.IsCtrl('K')) { Change(Buffer.DeleteToEnd); return; }
        if (key.IsCtrl('A')) { Move(Buffer.MoveHome, shift); return; }
        if (key.IsCtrl('E')) { Move(Buffer.MoveEnd, shift); return; }
        if (vk == 'F' && key.Alt && !key.Ctrl && !shift)
        {
            if (Buffer.HasSelection || !AcceptInlineSuggestion(wordOnly: true))
                Move(Buffer.MoveWordRight);
            return;
        }
        if ((vk == 0x0D && shift) || key.IsCtrl('J')) { Paste("\n"); return; }
        switch (vk)
        {
            case 0x0D: // Enter
                if (Menu.HasSelection) Confirm(enter: true);
                else if (_options.SmartMultilineEnter && IsIncompleteInput(Buffer.Text)) Paste("\n");
                else SubmittedLine = Buffer.Text;
                break;
            case 0x09: // BackTab previews the preceding item, never confirms.
                if (shift) SelectCompletion(previous: true);
                else if (_options.TabBehavior == TabBehavior.Cycle)
                {
                    if (Menu.Mode == MenuMode.HistoryList)
                    {
                        if (Menu.HasSelection) { if (Menu.PickNext()) Preview(); }
                        else { ToggleHistory(); SelectCompletion(confirmSingle: true); }
                    }
                    else if (CurrentGrid && Menu.HasSelection)
                    {
                        if (Menu.PickNext()) Preview();
                    }
                    else SelectCompletion(confirmSingle: true);
                }
                else if (Menu.HasSelection) Confirm();
                else
                {
                    if (Menu.Mode == MenuMode.HistoryList) ToggleHistory();
                    SelectCompletion(confirmSingle: true);
                }
                break;
            case 0x1B: // Escape
                if (Menu.Mode == MenuMode.HistoryList) ToggleHistory();
                else if (Menu.HasSelection) UndoPreview();
                else if (Buffer.HasSelection) Buffer.ClearSelection();
                else if (Menu.Mode != MenuMode.Hidden || _awaiting || (_options.LayoutMode == LayoutMode.StackedSections && ShowSecondaryHistory))
                {
                    _suppressInline = true;
                    Invalidate(request: false);
                }
                else if (InlineSuggestion is not null) _suppressInline = true;
                else if (Buffer.Length > 0) Change(() => { Buffer.Clear(); return true; });
                break;
            case 0x21: // PageUp
            case 0x22: // PageDown
                if (Menu.Mode == MenuMode.HistoryList || CurrentGrid)
                {
                    if (vk == 0x22 ? Menu.PageDown() : Menu.PageUp()) Preview();
                }
                break;
            case 0x26: // Up
            case 0x28: // Down
                bool up = vk == 0x26;
                if (shift || (!Menu.HasSelection && Menu.Mode != MenuMode.HistoryList &&
                    (up ? Buffer.Text.AsSpan(0, Buffer.Cursor) : Buffer.Text.AsSpan(Buffer.Cursor)).Contains('\n')))
                    Move(() => Buffer.MoveVertical(up ? -1 : 1, ref _goalColumn), shift);
                else if (Menu.Mode == MenuMode.HistoryList || Menu.HasSelection)
                {
                    if (!Menu.HasSelection || !up) { if (Menu.MoveDown()) Preview(); }
                    else if (Menu.MoveUp()) Preview();
                    else if (Menu.Mode == MenuMode.HistoryList) ToggleHistory();
                    else UndoPreview();
                }
                else if (up) ToggleHistory(); else SelectCompletion();
                break;
            case 0x25: // Left
            case 0x27: // Right
                bool left = vk == 0x25;
                if (!ctrl && !shift && CurrentGrid && Menu.HasSelection)
                {
                    if (left ? Menu.MoveLeft() : Menu.MoveRight()) Preview();
                }
                else if (!left && !shift && !Buffer.HasSelection && AcceptInlineSuggestion(wordOnly: ctrl)) { }
                else if (ctrl) Move(left ? Buffer.MoveWordLeft : Buffer.MoveWordRight, shift);
                else Move(left ? Buffer.MoveLeft : Buffer.MoveRight, shift, collapseLeft: left);
                break;
            case 0x24: Move(ctrl ? Buffer.MoveHome : Buffer.MoveLineStart, shift); break;
            case 0x23:
                if (!shift && !Buffer.HasSelection && AcceptInlineSuggestion(wordOnly: false)) break;
                Move(ctrl ? Buffer.MoveEnd : Buffer.MoveLineEnd, shift);
                break;
            case 0x08: Change(ctrl || key.Alt || key.UnicodeChar == '\x7f' ? Buffer.DeleteWordBackward : Buffer.Backspace); break;
            case 0x2E: Change(ctrl ? Buffer.DeleteWordForward : Buffer.Delete); break;
            case KeyBindings.VkSelectAll:
                if (Buffer.Length > 0)
                {
                    var before = _origin;
                    _origin = null;
                    if (before is { } state && state.Text != Buffer.Text) _journal.Record(state);
                    if (Buffer.SelectAll() || Menu.Mode != MenuMode.Hidden || before.HasValue)
                        Invalidate(request: false);
                }
                break;
            case KeyBindings.VkAcceptSuggestion:
                AcceptInlineSuggestion(wordOnly: false);
                break;
            case KeyBindings.VkAcceptSuggestionWord:
                AcceptInlineSuggestion(wordOnly: true);
                break;
            default:
                if (vk == 0 && key.UnicodeChar == '\x7f') Change(Buffer.DeleteWordBackward);
                else if (!ctrl && !key.Alt && !char.IsControl(key.UnicodeChar)) Insert(key.UnicodeChar);
                break;
        }
    }
}
