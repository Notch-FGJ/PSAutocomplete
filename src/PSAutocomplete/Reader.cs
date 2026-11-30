using System.Management.Automation;

namespace PSAutocomplete;

public static class Reader
{
    private static readonly Lazy<HistoryStore> SharedHistory = new(() => new HistoryStore());

    // Win32 Virtual-Key codes
    private const ushort VkBack = 0x08;
    private const ushort VkTab = 0x09;
    private const ushort VkReturn = 0x0D;
    private const ushort VkEscape = 0x1B;
    private const ushort VkEnd = 0x23;
    private const ushort VkHome = 0x24;
    private const ushort VkLeft = 0x25;
    private const ushort VkUp = 0x26;
    private const ushort VkRight = 0x27;
    private const ushort VkDown = 0x28;
    private const ushort VkDelete = 0x2E;

    public static string ReadLine()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            return Console.ReadLine() ?? string.Empty;

        using var consoleScope = new ConsoleModeScope();
        using var engine = new CompletionEngine();
        using var uiWake = new EventWaitHandle(false, EventResetMode.AutoReset);

        var renderer = new TerminalRenderer();
        renderer.CaptureOrigin();

        var buffer = new LineBuffer();
        var menu = new MenuState();
        var history = SharedHistory.Value;

        object snapshotLock = new();
        CompletionSnapshot? latestSnapshot = null;
        string submittedLine = string.Empty;
        bool canceled = false;

        long revision = 0;
        bool selectOnNextCompletion = false;

        void PostCompletionSnapshot(CompletionSnapshot snap)
        {
            lock (snapshotLock)
            {
                latestSnapshot = snap;
            }
            uiWake.Set();
        }

        void TriggerCompletion(bool allowEmpty = false)
        {
            long rev = Interlocked.Increment(ref revision);
            engine.Request(buffer.Text, buffer.Cursor, rev, allowEmpty);
        }

        string? selectionOriginText = null;
        int selectionOriginCursor = 0;

        static string FormatReplacement(CompletionItem item)
        {
            string replacement = item.CompletionText;
            if (item.ResultType == CompletionResultType.ProviderContainer
                && !replacement.EndsWith('\\')
                && !replacement.EndsWith('/')
                && !replacement.EndsWith('\'')
                && !replacement.EndsWith('"'))
            {
                replacement += "\\";
            }
            return replacement;
        }

        void PreviewSelectedIntoBuffer()
        {
            if (selectionOriginText is null || !menu.HasSelection)
                return;

            if (menu.Mode == MenuMode.HistoryList)
            {
                string? hist = menu.GetSelectedHistory();
                if (hist is not null)
                    buffer.SetText(hist);
                return;
            }

            if (menu.Mode == MenuMode.CompletionGrid && menu.Completions is not null)
            {
                CompletionItem? item = menu.GetSelectedCompletion();
                if (item is null)
                    return;

                buffer.SetText(selectionOriginText, selectionOriginCursor);
                buffer.ReplaceRange(
                    menu.Completions.ReplacementIndex,
                    menu.Completions.ReplacementLength,
                    FormatReplacement(item));
            }
        }

        void BeginSelectionPreview()
        {
            if (selectionOriginText is null)
            {
                selectionOriginText = buffer.Text;
                selectionOriginCursor = buffer.Cursor;
            }
            PreviewSelectedIntoBuffer();
        }

        void UndoSelectionPreview()
        {
            if (selectionOriginText is not null)
            {
                buffer.SetText(selectionOriginText, selectionOriginCursor);
                selectionOriginText = null;
            }
        }

        void DetachSelectionKeepingBuffer()
        {
            selectionOriginText = null;
            if (menu.Mode == MenuMode.HistoryList)
                menu.Hide();
            else
                menu.ClearSelection();
        }

        void CommitSelectionAndContinue()
        {
            if (selectionOriginText is not null)
                PreviewSelectedIntoBuffer();
            selectionOriginText = null;

            if (menu.Mode == MenuMode.HistoryList)
                menu.Hide();
            else
                menu.ClearSelection();

            if (buffer.Length > 0)
                TriggerCompletion();
        }

        void ExitHistoryToCompletions(bool undoPreview)
        {
            if (undoPreview)
                UndoSelectionPreview();
            else
                selectionOriginText = null;

            if (!menu.RestoreCompletionPreview(buffer.Text) && buffer.Length > 0)
                TriggerCompletion();
        }

        var inputThread = new Thread(() =>
        {
            var records = new InputRecord[64];
            nint wakeHandle = uiWake.SafeWaitHandle.DangerousGetHandle();
            bool running = true;
            bool dirty = true;

            while (running)
            {
                // Merge latest completion snapshot if its revision matches current buffer state.
                CompletionSnapshot? arrived;
                lock (snapshotLock)
                {
                    arrived = latestSnapshot;
                    latestSnapshot = null;
                }

                if (arrived is not null && arrived.Revision == Volatile.Read(ref revision))
                {
                    bool autoSelect = selectOnNextCompletion;
                    menu.UpdateCompletions(arrived, autoSelectFirst: autoSelect);
                    selectOnNextCompletion = false;
                    if (autoSelect && menu.HasSelection)
                        BeginSelectionPreview();
                    dirty = true;
                }

                if (dirty)
                {
                    renderer.Render(buffer, menu, engine.IsBusy);
                    dirty = false;
                }

                int waitResult = consoleScope.WaitForInputOrWake(wakeHandle, 80);
                if (waitResult == 1)
                {
                    // Woken by completion result arrival.
                    continue;
                }

                if (waitResult != 0)
                    continue;

                int count = consoleScope.DrainConsoleEvents(records);
                if (count == 0)
                    continue;

                bool textChanged = false;
                bool cursorMoved = false;

                for (int i = 0; i < count && running; i++)
                {
                    InputRecord rec = records[i];
                    if (rec.EventType == ConsoleModeScope.WindowBufferSizeEventType)
                    {
                        dirty = true;
                        continue;
                    }

                    if (rec.EventType != ConsoleModeScope.KeyEventType)
                        continue;

                    KeyEventRecord key = rec.KeyEvent;
                    if (key.bKeyDown == 0 && (key.wVirtualKeyCode != 0 || key.UnicodeChar == '\0'))
                        continue;

                    int repeat = Math.Max(1, (int)key.wRepeatCount);
                    for (int rep = 0; rep < repeat && running; rep++)
                    {
                        bool ctrl = (key.dwControlKeyState & (ConsoleModeScope.LeftCtrlPressed | ConsoleModeScope.RightCtrlPressed)) != 0;
                        bool alt = (key.dwControlKeyState & (ConsoleModeScope.LeftAltPressed | ConsoleModeScope.RightAltPressed)) != 0;
                        ushort vk = key.wVirtualKeyCode;
                        char ch = key.UnicodeChar;

                        // Ignore bare modifier key presses.
                        if (vk is 0x10 or 0x11 or 0x12 or 0x14 or 0x90 or 0x91)
                            continue;

                        // Ctrl+C: cancel current line cleanly without killing pwsh.
                        if (ctrl && !alt && (vk == 'C' || ch == '\u0003'))
                        {
                            canceled = true;
                            submittedLine = string.Empty;
                            running = false;
                            break;
                        }

                        // Ctrl+D on empty buffer: exit shell cleanly.
                        if (ctrl && !alt && (vk == 'D' || ch == '\u0004') && buffer.Length == 0)
                        {
                            submittedLine = "exit";
                            running = false;
                            break;
                        }

                        // Ctrl+R: toggle between History list mode and Completion grid mode.
                        if (ctrl && !alt && (vk == 'R' || ch == '\u0012'))
                        {
                            if (menu.Mode == MenuMode.HistoryList)
                            {
                                ExitHistoryToCompletions(undoPreview: true);
                            }
                            else
                            {
                                UndoSelectionPreview();
                                string query = buffer.Text;
                                menu.EnterHistory(history.Search(query), selectFirst: true);
                                if (menu.HasSelection)
                                    BeginSelectionPreview();
                            }
                            dirty = true;
                            continue;
                        }

                        // Ctrl+W: delete word backward (takes over previewed text seamlessly).
                        if (ctrl && !alt && (vk == 'W' || ch == '\u0017'))
                        {
                            DetachSelectionKeepingBuffer();
                            if (buffer.DeleteWordBackward())
                            {
                                textChanged = true;
                                dirty = true;
                            }
                            continue;
                        }

                        // Ctrl+U: delete to start of line.
                        if (ctrl && !alt && (vk == 'U' || ch == '\u0015'))
                        {
                            DetachSelectionKeepingBuffer();
                            if (buffer.DeleteToStart())
                            {
                                textChanged = true;
                                dirty = true;
                            }
                            continue;
                        }

                        // Ctrl+K: delete to end of line.
                        if (ctrl && !alt && (vk == 'K' || ch == '\u000B'))
                        {
                            DetachSelectionKeepingBuffer();
                            if (buffer.DeleteToEnd())
                            {
                                textChanged = true;
                                dirty = true;
                            }
                            continue;
                        }

                        // Ctrl+A / Ctrl+E: Home / End (takes over previewed text seamlessly).
                        if (ctrl && !alt && (vk == 'A' || ch == '\u0001'))
                        {
                            DetachSelectionKeepingBuffer();
                            buffer.MoveHome();
                            cursorMoved = true;
                            dirty = true;
                            continue;
                        }
                        if (ctrl && !alt && (vk == 'E' || ch == '\u0005'))
                        {
                            DetachSelectionKeepingBuffer();
                            buffer.MoveEnd();
                            cursorMoved = true;
                            dirty = true;
                            continue;
                        }

                        switch (vk)
                        {
                            case VkReturn:
                                if (menu.HasSelection)
                                {
                                    CommitSelectionAndContinue();
                                    textChanged = false;
                                    dirty = true;
                                }
                                else
                                {
                                    submittedLine = buffer.Text;
                                    running = false;
                                }
                                break;

                            case VkTab:
                                if (menu.HasSelection)
                                {
                                    CommitSelectionAndContinue();
                                    textChanged = false;
                                    dirty = true;
                                }
                                else if (menu.Mode == MenuMode.CompletionGrid && menu.CurrentItemCount == 1)
                                {
                                    menu.EnterCompletionSelection();
                                    BeginSelectionPreview();
                                    CommitSelectionAndContinue();
                                    textChanged = false;
                                    dirty = true;
                                }
                                else if (menu.EnterCompletionSelection())
                                {
                                    BeginSelectionPreview();
                                    dirty = true;
                                }
                                else if (buffer.Length > 0)
                                {
                                    selectOnNextCompletion = true;
                                    TriggerCompletion(allowEmpty: true);
                                    dirty = true;
                                }
                                break;

                            case VkEscape:
                                if (menu.Mode == MenuMode.HistoryList)
                                {
                                    ExitHistoryToCompletions(undoPreview: true);
                                    dirty = true;
                                }
                                else if (menu.HasSelection)
                                {
                                    UndoSelectionPreview();
                                    menu.ClearSelection();
                                    dirty = true;
                                }
                                else if (menu.Mode != MenuMode.Hidden)
                                {
                                    menu.Hide();
                                    dirty = true;
                                }
                                else if (buffer.Length > 0)
                                {
                                    buffer.Clear();
                                    textChanged = true;
                                    dirty = true;
                                }
                                break;

                            case VkDown:
                                if (menu.Mode == MenuMode.HistoryList)
                                {
                                    if (menu.MoveDown())
                                        PreviewSelectedIntoBuffer();
                                    dirty = true;
                                }
                                else if (menu.HasSelection)
                                {
                                    if (menu.MoveDown())
                                        PreviewSelectedIntoBuffer();
                                    dirty = true;
                                }
                                else if (menu.EnterCompletionSelection())
                                {
                                    BeginSelectionPreview();
                                    dirty = true;
                                }
                                else if (buffer.Length > 0)
                                {
                                    selectOnNextCompletion = true;
                                    TriggerCompletion(allowEmpty: true);
                                    dirty = true;
                                }
                                break;

                            case VkUp:
                                if (menu.Mode == MenuMode.HistoryList)
                                {
                                    if (menu.MoveUp())
                                        PreviewSelectedIntoBuffer();
                                    else
                                        ExitHistoryToCompletions(undoPreview: true);
                                    dirty = true;
                                }
                                else if (menu.HasSelection)
                                {
                                    if (menu.MoveUp())
                                        PreviewSelectedIntoBuffer();
                                    else
                                        UndoSelectionPreview();
                                    dirty = true;
                                }
                                else
                                {
                                    string query = buffer.Text;
                                    menu.EnterHistory(history.Search(query), selectFirst: true);
                                    if (menu.HasSelection)
                                        BeginSelectionPreview();
                                    dirty = true;
                                }
                                break;

                            case VkLeft:
                                if (ctrl)
                                {
                                    DetachSelectionKeepingBuffer();
                                    if (buffer.MoveWordLeft()) { cursorMoved = true; dirty = true; }
                                }
                                else if (menu.Mode == MenuMode.CompletionGrid && menu.HasSelection)
                                {
                                    if (menu.MoveLeft())
                                        PreviewSelectedIntoBuffer();
                                    dirty = true;
                                }
                                else
                                {
                                    DetachSelectionKeepingBuffer();
                                    if (buffer.MoveLeft()) { cursorMoved = true; dirty = true; }
                                }
                                break;

                            case VkRight:
                                if (ctrl)
                                {
                                    DetachSelectionKeepingBuffer();
                                    if (buffer.MoveWordRight()) { cursorMoved = true; dirty = true; }
                                }
                                else if (menu.Mode == MenuMode.CompletionGrid && menu.HasSelection)
                                {
                                    if (menu.MoveRight())
                                        PreviewSelectedIntoBuffer();
                                    dirty = true;
                                }
                                else
                                {
                                    DetachSelectionKeepingBuffer();
                                    if (buffer.MoveRight()) { cursorMoved = true; dirty = true; }
                                }
                                break;

                            case VkHome:
                                DetachSelectionKeepingBuffer();
                                buffer.MoveHome();
                                cursorMoved = true;
                                dirty = true;
                                break;

                            case VkEnd:
                                DetachSelectionKeepingBuffer();
                                buffer.MoveEnd();
                                cursorMoved = true;
                                dirty = true;
                                break;

                            case VkBack:
                                DetachSelectionKeepingBuffer();
                                if (buffer.Backspace())
                                {
                                    textChanged = true;
                                    dirty = true;
                                }
                                break;

                            case VkDelete:
                                DetachSelectionKeepingBuffer();
                                if (buffer.Delete())
                                {
                                    textChanged = true;
                                    dirty = true;
                                }
                                break;

                            default:
                                if (!ctrl && !alt && ch >= ' ')
                                {
                                    DetachSelectionKeepingBuffer();
                                    buffer.Insert(ch);
                                    textChanged = true;
                                    dirty = true;
                                }
                                break;
                        }
                    }
                }

                if (!running)
                    break;

                if (textChanged)
                {
                    selectOnNextCompletion = false;
                    if (buffer.Length == 0)
                        menu.Hide();
                    TriggerCompletion();
                }
                else if (cursorMoved && menu.Mode == MenuMode.CompletionGrid && !menu.HasSelection)
                {
                    TriggerCompletion();
                }
            }

            if (canceled)
            {
                buffer.Clear();
                renderer.FinalizeLine(buffer, writeNewLine: false);
                Console.Write("\x1b[38;2;243;139;168m^C\x1b[0m\n");
            }
            else
            {
                renderer.FinalizeLine(buffer, writeNewLine: true);
            }

            engine.SignalShutdown();
        })
        {
            Name = "PSAutocomplete.InputRender",
            IsBackground = true,
        };

        inputThread.Start();

        // Host thread stays on the PowerShell Runspace thread to safely serve CommandCompletion.CompleteInput.
        engine.RunHostLoop(PostCompletionSnapshot);
        inputThread.Join();

        if (!canceled && !string.IsNullOrWhiteSpace(submittedLine))
            history.Add(submittedLine);

        return submittedLine;
    }

    /// <summary>
    /// Diagnostic helper: runs completion probes through the exact same dual-thread
    /// (background requester + host-thread CurrentRunspace) pipeline as ReadLine().
    /// </summary>
    public static string[] RunCompletionProbes(string[] inputs)
    {
        using var engine = new CompletionEngine();
        var results = new List<(CompletionSnapshot Snap, long ElapsedMs)>();
        var arrived = new AutoResetEvent(false);
        object gate = new();
        long startTick = 0;

        var driver = new Thread(() =>
        {
            long rev = 1;
            foreach (string text in inputs)
            {
                Volatile.Write(ref startTick, Environment.TickCount64);
                engine.Request(text, text.Length, rev, allowEmpty: false);

                long deadline = Environment.TickCount64 + 4000;
                while (Environment.TickCount64 < deadline)
                {
                    lock (gate)
                    {
                        if (results.Count >= rev)
                            break;
                    }
                    arrived.WaitOne(20);
                }
                rev++;
            }
            engine.SignalShutdown();
        })
        {
            IsBackground = true,
        };

        driver.Start();
        engine.RunHostLoop(snap =>
        {
            long elapsed = Environment.TickCount64 - Volatile.Read(ref startTick);
            lock (gate)
            {
                results.Add((snap, elapsed));
            }
            arrived.Set();
        });
        driver.Join();
        arrived.Dispose();

        var output = new string[results.Count];
        for (int i = 0; i < results.Count; i++)
        {
            var (snap, elapsed) = results[i];
            string preview = string.Join(", ", snap.Items.Take(5).Select(x => x.ListItemText));
            output[i] = $"Rev={snap.Revision} ({elapsed}ms) '{snap.InputText}' -> {snap.Items.Count} matches [{preview}]";
        }
        return output;
    }
}
