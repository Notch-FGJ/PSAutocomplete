using System.Runtime.ExceptionServices;

namespace PSAutocomplete;

public static class Reader
{
    private static readonly Lazy<HistoryStore> SharedHistory = new(() => new HistoryStore());

    public static string ReadLine() => ReadLine(false);

    public static string ReadLine(bool vtInput)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            return Console.ReadLine() ?? string.Empty;

        return ReadInteractiveLine(SharedHistory.Value, vtInput);
    }

    internal static string ReadInteractiveLine(HistoryStore history, bool vtInput = false, ITextClipboard? clipboard = null, EditorOptions? options = null,
                                               ICompletionObserver? observer = null, IReadOnlyDictionary<string,CliSpec>? specs = null, NativeAdapterSession? adapters = null)
    {
        options ??= new();
        using var console = new ConsoleModeScope(vtInput);
        using var engine = new CompletionEngine(options.AutoAppendDirectorySeparator, adapters);
        using var wake = new AutoResetEvent(false);
        var renderer = new TerminalRenderer(options, history);
        renderer.CaptureOrigin();
        var editor = new LineEditor(history, clipboard ?? WindowsClipboard.Instance, options, new FastCompletion(history, options, specs ?? new SpecRegistry().Snapshot(options)), observer);
        var vt = vtInput ? new VtInputDecoder(editor) : null;
        CompletionSnapshot? latest = null;
        ExceptionDispatchInfo? inputError = null;

        var inputThread = new Thread(() =>
        {
            try
            {
                var records = new InputRecord[64];
                bool dirty = true, resizePending = false, idleReflow = false;
                while (!editor.Finished && !engine.IsShutdown)
                {
                    if (Interlocked.Exchange(ref latest, null) is { } snap)
                        dirty |= editor.Apply(snap);
                    if (editor.TakeClearScreenRequest())
                    {
                        renderer.ClearScreen(editor.Buffer);
                        dirty = true;
                    }
                    if (dirty || idleReflow)
                    {
                        if (renderer.Render(editor.Buffer, editor.Menu, editor.AwaitingCompletion, editor.FilterText, editor.ShowSecondaryHistory, resizeOnly: !dirty, ghostText: editor.InlineSuggestion) && observer is not null)
                            editor.GridWritten();
                        dirty = resizePending = idleReflow = false;
                    }
                    int ready = console.WaitForInputOrWake(wake.SafeWaitHandle.DangerousGetHandle(), (uint)(vt?.WaitMilliseconds ?? 80));
                    if (ready != 0)
                    {
                        if (ready < 0)
                        {
                            idleReflow = resizePending || renderer.NeedsResizeRetry;
                            if (vt is not null) dirty |= vt.FinishLoneEscape();
                        }
                        continue;
                    }
                    // With custom bindings any decoded chord could submit. Leave the OS tail for its next reader.
                    int count = console.DrainConsoleEvents(records, options.Bindings.HasCustom ? 1 : records.Length);
                    for (int i = 0; i < count; i++)
                    {
                        ref var rec = ref records[i];
                        // Let the terminal reflow between drag events. Actual edits still
                        // paint immediately; menus and clipped views settle on the idle wake.
                        if (rec.EventType == ConsoleModeScope.WindowBufferSizeEventType) resizePending = true;
                        if (rec.EventType != ConsoleModeScope.KeyEventType) continue;
                        ushort remaining;
                        dirty |= vt is null ? editor.HandleKey(rec.KeyEvent, out remaining) : vt.Feed(rec.KeyEvent, out remaining);
                        if (remaining > 0) ConsoleModeScope.CarryBoundaryRepeat(rec, remaining);
                        if (editor.Finished) break;
                    }
                    editor.FlushRequest(engine.Request);
                }
                if (editor.Finished)
                {
                    if (editor.TakeClearScreenRequest()) renderer.ClearScreen(editor.Buffer);
                    renderer.FinalizeLine(editor.Buffer, writeNewLine: !editor.Canceled);
                    if (editor.Canceled) Console.Write(options.Palette["Error"] + "^C\x1b[0m\r\n");
                }
            }
            catch (Exception ex) { inputError = ExceptionDispatchInfo.Capture(ex); }
            finally { engine.SignalShutdown(); }
        }) { Name = "PSAutocomplete.InputRender", IsBackground = true };

        inputThread.Start();
        try
        {
            engine.RunHostLoop(snap => { observer?.NativeReady(snap.Revision); Interlocked.Exchange(ref latest, snap); wake.Set(); });
        }
        finally
        {
            engine.SignalShutdown();
            wake.Set();
            inputThread.Join();
        }
        inputError?.Throw();
        if (!editor.Canceled && editor.SubmittedLine is { } line)
            history.Add(line);
        return editor.SubmittedLine ?? string.Empty;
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
