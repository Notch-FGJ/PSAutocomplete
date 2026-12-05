using System.Management.Automation;
using System.Text.Json;

namespace PSAutocomplete.Tests;

// Runs inside pwsh so native integration uses the host's real SMA assembly/runspace.
public static class Phase1A
{
    internal const int Tab = 9, Enter = 13, Esc = 27, Left = 37, Up = 38, Right = 39, Down = 40;

    internal static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static KeyEventRecord Key(int vk, char ch = '\0', bool ctrl = false, bool down = true, ushort repeat = 1, bool shift = false, bool alt = false) =>
        new() { bKeyDown = down ? 1 : 0, wVirtualKeyCode = (ushort)vk, UnicodeChar = ch,
                dwControlKeyState = (ctrl ? ConsoleModeScope.LeftCtrlPressed : 0) | (shift ? ConsoleModeScope.ShiftPressed : 0) | (alt ? ConsoleModeScope.LeftAltPressed : 0), wRepeatCount = repeat };
    internal static void Press(LineEditor e, int vk, bool ctrl = false, bool shift = false) => e.HandleKey(Key(vk, ctrl: ctrl, shift: shift), out _);
    internal static void Type(LineEditor e, string text)
    {
        foreach (char ch in text) e.HandleKey(Key(0, ch), out _);
    }
    internal static LineEditor Editor(HistoryStore history, string text)
    {
        var e = new LineEditor(history); Type(e, text); return e;
    }

    internal static CompletionSnapshot Pending(LineEditor e, params string[] values)
    {
        CompletionSnapshot? snap = null;
        e.FlushRequest(q => snap = new(q.Revision, q.Text, q.Cursor, 0, q.Text.Length,
            values.Select(v => new CompletionItem(v, v, v, CompletionResultType.Command)).ToArray()));
        return snap ?? throw new InvalidOperationException("Expected a pending request");
    }
    internal static void State(LineEditor e, string text, bool selected = false, int? cursor = null) =>
        Check(!e.Finished && e.Buffer.Text == text && e.Menu.HasSelection == selected && e.Buffer.Cursor == (cursor ?? text.Length),
            $"Expected editing '{text}' at {cursor ?? text.Length} selected={selected}; got '{e.Buffer.Text}' at {e.Buffer.Cursor}, {e.Menu.Mode}:{e.Menu.SelectedIndex}, submitted='{e.SubmittedLine}'");

    public static string ReadPrivateLine(string path) => Reader.ReadInteractiveLine(new HistoryStore(path));

    public static string[] Replay()
    {
        string file = Path.GetTempFileName();
        try
        {
            var h = new HistoryStore(file);
            var passed = new List<string>();
            void Run(string name, Action test) { test(); passed.Add(name); }
            Run("Same-batch edit/Tab, wrong version/text/cursor, late result", () =>
            {
                var e = Editor(h, "Get-Ch"); var old = Pending(e, "Get-ChildItem"); e.Apply(old);
                Type(e, "i"); Check(e.Menu.Mode == MenuMode.CompletionGrid && !e.Menu.HasSelection && e.AwaitingCompletion, "grid flashed closed during refresh");
                Press(e, Tab); State(e, "Get-Chi");
                var fresh = Pending(e, "Get-ChildItem");
                Check(!e.Apply(old) && !e.Apply(fresh with { Cursor = 2 }) && !e.Apply(fresh with { InputText = "bad" }), "accepted a stale snapshot");
                Check(e.Apply(fresh), "fresh result was lost"); State(e, "Get-ChildItem", true);
                Press(e, Esc); State(e, "Get-Chi"); Press(e, Tab); State(e, "Get-ChildItem");
                Press(e, Enter); Check(e.SubmittedLine == "Get-ChildItem", "single visible Tab didn't commit");
            });
            Run("Navigation after dispatch reuses a pending native request, edits and dismissal still supersede it", () =>
            {
                foreach (var (vk, reverse) in new[]{(Down,false),(Tab,false),(Tab,true)})
                {
                    var e = Editor(h,"rg --"); var sent = Pending(e,"first","last");
                    for (int i=0; i<3; i++) { Press(e,vk,shift:reverse); e.FlushRequest(_=>throw new Exception("navigation reissued request")); }
                    Check(e.Apply(sent),"rejected same-revision result"); State(e,reverse ? "last" : "first",true);
                    Press(e,Esc); State(e,"rg --");
                }
                var x = Editor(h,"old"); var stale = Pending(x,"old!"); x.Apply(stale); Type(x,"x");
                var inflight = Pending(x,"fresh"); Press(x,Tab); x.FlushRequest(_=>throw new Exception("stale grid reissued request"));
                Check(!x.Apply(stale),"applied stale grid"); Type(x,"y"); Check(!x.Apply(inflight),"accepted after edit");
                var fresh = Pending(x,"new"); Press(x,Down); Press(x,Esc); Check(!x.Apply(fresh),"dismissed result reopened");
                x = Editor(h," "); x.FlushRequest(_=>throw new Exception("automatic blank lookup")); Press(x,Tab);
                bool explicitLookup=false; x.FlushRequest(q=>explicitLookup=q.AllowEmpty); Check(explicitLookup,"lost explicit whitespace Tab");
            });
            Run("Modified keys cannot submit or confirm; BackTab cycles without changing the draft", () =>
            {
                var e = Editor(h,"two words");
                e.HandleKey(Key(Enter,'\r',ctrl:true),out _); e.HandleKey(Key(Enter,'\r',alt:true),out _);
                State(e,"two words");
                e.HandleKey(Key(Enter,'\n',ctrl:true),out _); State(e,"two words\n");
                var opts = new EditorOptions { EnterBehaviorWhenSelected=EnterBehavior.ConfirmAndExecute };
                e=new(h,options:opts); Type(e,"x"); e.Apply(Pending(e,"a","b","c")); Press(e,Down); State(e,"a",true);
                e.HandleKey(Key(Enter,'\r',alt:true),out _); e.HandleKey(Key(Enter,'\r',ctrl:true),out _);
                e.HandleKey(Key(Tab,'\t',ctrl:true),out _);
                e.HandleKey(Key(Up,ctrl:true),out _); e.HandleKey(Key(Up,alt:true),out _);
                e.HandleKey(Key(46,alt:true),out _); State(e,"a",true);
                Press(e,Tab,shift:true); State(e,"c",true); Press(e,Tab,shift:true); State(e,"b",true); Press(e,Esc); State(e,"x");
                e.HandleKey(Key(Up,ctrl:true),out _); Check(e.Menu.Mode != MenuMode.HistoryList,"Ctrl+Up opened history");
                e.HandleKey(Key(46,alt:true),out _); State(e,"x");
                e=Editor(h,"alpha beta"); e.HandleKey(Key(8,'\b',alt:true),out _); State(e,"alpha ");
                e=Editor(h,"cmd"); e.Apply(Pending(e,"cmd word","cmd other")); Press(e,Down);
                e.HandleKey(Key(8,'\b',alt:true),out _); State(e,"cmd ");
                opts = new EditorOptions { KeyMap=new(){["Ctrl+Enter"]="AcceptLine",["Ctrl+J"]="Ignore"} }; opts.Validate();
                e=new(h,options:opts); Type(e,"bound"); e.HandleKey(Key(Enter,'\n',ctrl:true),out _);
                Check(e.SubmittedLine=="bound","explicit physical chord did not win");
            });
            Run("Middle-of-line replacement, cursor-only invalidation, exact Esc", () =>
            {
                var e = Editor(h, "ab tail"); var old = Pending(e, "other"); e.Apply(old);
                Press(e, 36); Press(e, Right); Press(e, Down); State(e, "ab tail", cursor: 1);
                var fresh = Pending(e, "alpha") with { ReplacementLength = 2 };
                Check(!e.Apply(old) && e.Apply(fresh), "cursor mismatch accepted"); State(e, "alpha tail", true, 5);
                Press(e, Esc); State(e, "ab tail", cursor: 1);
            });
            Run("Grid navigation, top edge, preview takeover, two-step Enter", () =>
            {
                var e = Editor(h, "g"); e.Apply(Pending(e, "g1", "g2", "g3", "g4")); e.Menu.GridColumns = 2;
                Press(e, Tab); State(e, "g1", true); Press(e, Right); State(e, "g2", true);
                Press(e, Down); State(e, "g4", true); Press(e, Up); Press(e, Up); State(e, "g");
                Press(e, Down); Type(e, " "); State(e, "g1 "); Press(e, 8); State(e, "g1");
                e.Apply(Pending(e, "g1-a", "g1-b")); Press(e, Down); Press(e, Right); Press(e, Enter); State(e, "g1-b");
                Press(e, Enter); Check(e.SubmittedLine == "g1-b", "second Enter didn't submit");
            });
            Run("Word deletion and Home/End take over the preview", () =>
            {
                var e = Editor(h, "cmd"); e.Apply(Pending(e, "cmd word", "cmd other"));
                Press(e, Down); Press(e, 'W', true); State(e, "cmd ");
                Press(e, 'A', true); State(e, "cmd ", cursor: 0); Press(e, 'E', true); State(e, "cmd ");
                Press(e, Left, ctrl: true); Press(e, 'K', true); State(e, "");
            });
            Run("Directory Tab confirms and requests children", () =>
            {
                var e = Editor(h, "cd f"); var q = Pending(e);
                var dir = new CompletionItem("foo", "foo", "foo", CompletionResultType.ProviderContainer);
                e.Apply(q with { ReplacementIndex = 3, ReplacementLength = 1, Items = [dir] });
                Press(e, Tab); State(e, @"cd foo\"); Check(Pending(e).InputText == @"cd foo\", "children not requested");
            });
            Run("Quoted directory edits preserve the closing quote, suffix, caret and distinct edits", () =>
            {
                foreach (char quote in new[]{'\'','"'})
                {
                    string path = $"{quote}.\\two words{quote}", withSep = path.Insert(path.Length-1,"\\");
                    var dir = new CompletionItem(path,"dir","",CompletionResultType.ProviderContainer);
                    Check(dir.Insertion(false)==(path,path.Length),"disabled separator moved caret");
                    Check((dir with {CompletionText="& "+path}).Insertion(true)==("& "+withSep,2+withSep.Length-1),"command-position path lost invocation operator or caret");
                    foreach (char sep in new[]{'\\','/'}) {
                        string ready = path.Insert(path.Length-1,sep.ToString());
                        Check((dir with {CompletionText=ready}).Insertion(true)==(ready,ready.Length-1),"doubled quoted separator");
                    }
                    var literal = dir with {CompletionText=withSep, ResultType=CompletionResultType.ParameterValue};
                    var e=Editor(h,"cd f tail"); Press(e,36); for(int i=0;i<4;i++) Press(e,Right);
                    var q=Pending(e) with {ReplacementIndex=3,ReplacementLength=1,Items=[dir]};
                    Check(q.Append(q with {Items=[literal]},true).Items.Count==2,"same text, distinct caret collapsed");
                    e.Apply(q); Press(e,Down); State(e,"cd "+withSep+" tail",true,3+withSep.Length-1);
                    Press(e,Esc); State(e,"cd f tail",cursor:4); Press(e,Tab);
                    var child=Pending(e); Check(child.InputText=="cd "+withSep+" tail" && child.Cursor==3+withSep.Length-1,"children queried outside quote");
                    Type(e,"x"); State(e,"cd "+withSep.Insert(withSep.Length-1,"x")+" tail",cursor:3+withSep.Length);
                }
            });
            Run("History switch/undo/confirm and left-arrow takeover", () =>
            {
                h.Add("run old"); h.Add("run recent"); var e = Editor(h, "run"); var q = Pending(e, "runner"); e.Apply(q);
                Press(e, Down); Press(e, 'R', true); State(e, "run"); Press(e, Down); State(e, "run recent", true);
                Press(e, Down); State(e, "run old", true); Press(e, Esc); State(e, "run");
                Check(e.Menu.Mode == MenuMode.CompletionGrid, "previous grid not restored");
                Press(e, Up); Press(e, Down); Press(e, Up); State(e, "run"); Press(e, Up); Press(e, Down); Press(e, Left); Type(e, "!"); State(e, "run recen!t", cursor: 10);
                var other = Editor(h, "run"); Press(other, 'R', true); var waiting = Pending(other, "runner");
                Check(waiting.InputText == "run" && other.Apply(waiting), "history preview changed pending request base");
                State(other, "run"); Press(other, Down); State(other, "run recent", true); Press(other, Enter); State(other, "run recent");
                Press(other, Enter); Check(other.SubmittedLine == "run recent", "history confirmation submitted wrong text");
            });
            Run("History filtering and explicit preview branches", () =>
            {
                foreach (string line in new[] { "hello", "hello2", "hello23" }) h.Add(line);
                var e = Editor(h, "hello"); var late = Pending(e, "old"); Press(e, 'R', true); State(e, "hello");
                Check(e.Menu.HistoryItems.SequenceEqual(new[] { "hello23", "hello2", "hello" }), "wrong history order");
                Type(e, "2"); State(e, "hello2");
                Check(e.Menu.HistoryItems.SequenceEqual(new[] { "hello23", "hello2" }) && !e.Apply(late), "history query lost to stale native results");
                e.FlushRequest(_ => throw new InvalidOperationException("requested native completion during filtering"));
                Press(e, Down); State(e, "hello23", true); Press(e, Esc); State(e, "hello2");
                Press(e, 8); Press(e, 'R', true); Press(e, Down); State(e, "hello23", true);
                Press(e, Esc); State(e, "hello"); Press(e, 'R', true); Press(e, Down); Type(e, "X"); State(e, "hello23X");
                Check(e.Menu.Mode == MenuMode.HistoryList && e.Menu.HistoryItems.Count == 0, "zero matches must stay in history");
                Press(e, 8); State(e, "hello23"); Check(e.Menu.HistoryItems.Count == 1, "backspace did not refilter");
                Type(e, "X"); Press(e, Esc); State(e, "hello23X"); Check(e.Menu.Mode != MenuMode.HistoryList, "Esc did not leave history");
                Press(e, 'R', true); Press(e, Enter); Check(e.SubmittedLine == "hello23X", "unselected Enter did not submit query");
            });
            Run("Dismiss/cancel, pending navigation then typing, empty Ctrl+D", () =>
            {
                var e = Editor(h, "a"); Press(e, Down); var late = Pending(e, "abc"); Press(e, Esc);
                Check(!e.Apply(late) && e.Menu.Mode == MenuMode.Hidden, "dismissed menu reopened"); State(e, "a");
                Press(e, Down); Type(e, "b"); e.Apply(Pending(e, "abc")); State(e, "ab");
                Press(e, Esc); State(e, "ab"); Press(e, Esc); State(e, "");
                Type(e, "c"); late = Pending(e, "cd"); Press(e, 'C', true);
                Check(e.Canceled && e.SubmittedLine == "" && !e.Apply(late), "canceled line changed");
                var empty = Editor(h, ""); Press(empty, 'D', true); Check(empty.SubmittedLine == "exit", "empty Ctrl+D");
            });
            Run("ConPTY UTF-16 down/up pairs, release-only text, scalar cursor/delete", () =>
            {
                var e = Editor(h, "");
                foreach (char unit in "中中😀")
                {
                    e.HandleKey(Key(0, unit), out _);
                    e.FlushRequest(q => Check(!char.IsHighSurrogate(q.Text[^1]), "sent half a pair to completion"));
                    e.HandleKey(Key(0, unit, down: false), out _);
                }
                State(e, "中中😀"); e.HandleKey(Key(0, '文', down: false), out _); State(e, "中中😀文");
                Press(e, Left); Press(e, Left); State(e, "中中😀文", cursor: 2);
                Press(e, Right); Press(e, 8); State(e, "中中文", cursor: 2);
                Type(e, "😀"); var q = Pending(e, "x");
                Check(e.Apply(q with { ReplacementIndex = 3, ReplacementLength = 1 }) &&
                    e.Menu.Mode == MenuMode.Hidden && !e.AwaitingCompletion, "bad surrogate range did not resolve as an empty result");
                Press(e, Left); Press(e, 46); State(e, "中中文", cursor: 2);
            });
            Run("OS batch stops at submission, repeated Enter and Ctrl+C/D boundaries", () =>
            {
                InputRecord Rec(KeyEventRecord k) => new() { EventType = ConsoleModeScope.KeyEventType, KeyEvent = k };
                var batch = "one".Select(c => Rec(Key(0, c))).Append(Rec(Key(Enter, repeat: 2)))
                    .Concat("two".Select(c => Rec(Key(0, c)))).Append(Rec(Key(Enter))).ToArray();
                int n = ConsoleModeScope.ReadablePrefix(batch); Check(n == 4, "prefetched the next command");
                var first = Editor(h, ""); ushort rem = 0;
                foreach (var r in batch[..n]) first.HandleKey(r.KeyEvent, out rem);
                Check(first.SubmittedLine == "one" && rem == 1, "lost a repeated terminator");
                ConsoleModeScope.CarryBoundaryRepeat(batch[n-1], rem);
                using var scope = new ConsoleModeScope(); var carry = new InputRecord[1];
                Check(scope.WaitForInputOrWake(0) == 0 && scope.DrainConsoleEvents(carry) == 1, "repeat not available to next reader");
                var second = Editor(h, ""); second.HandleKey(carry[0].KeyEvent, out rem); Check(second.SubmittedLine == "" && rem == 0, "extra Enter not consumed once");
                var third = Editor(h, ""); foreach (var r in batch[n..]) third.HandleKey(r.KeyEvent, out _);
                Check(third.SubmittedLine == "two", "lost input after Enter");
                foreach (char c in "CD") Check(ConsoleModeScope.ReadablePrefix([Rec(Key(c, ctrl:true)), batch[0]]) == 1, "read past Ctrl+" + c);
            });
            Run("SmartMultilineEnter continues incomplete syntax and submits complete or disabled lines", () =>
            {
                foreach (string incomplete in new[] { "'unclosed", "\"unclosed", "if ($true) {", "Get-ChildItem |", "echo `" })
                {
                    var e = Editor(h, incomplete);
                    Press(e, Enter);
                    State(e, incomplete + "\n");
                }
                var block = Editor(h, "if ($true) {");
                Press(block, Enter); Type(block, "1}"); Press(block, Enter);
                Check(block.SubmittedLine == "if ($true) {\n1}", "completed multiline block did not submit");
                var syntaxErr = Editor(h, "echo )"); Press(syntaxErr, Enter);
                Check(syntaxErr.SubmittedLine == "echo )", "non-incomplete syntax error got trapped in multiline");
                var raw = new LineEditor(h, options: new EditorOptions { SmartMultilineEnter = false });
                Type(raw, "if ($true) {"); Press(raw, Enter);
                Check(raw.SubmittedLine == "if ($true) {", "SmartMultilineEnter=false still inserted newline");
            });
            Run("AutoAppendSpace pads eligible confirmations once without breaking undo, = flags, dirs or execute", () =>
            {
                var o = new EditorOptions { AutoAppendSpace = true };
                var e = new LineEditor(h, options: o); Type(e, "Get-Ch"); e.Apply(Pending(e, "Get-ChildItem"));
                Press(e, Tab); State(e, "Get-ChildItem ");
                Check(Pending(e).InputText == "Get-ChildItem ", "next-level completion not requested after auto space");
                Press(e, 'Z', true); State(e, "Get-Ch");

                // Trailing = option, directory, history, variable, and existing trailing space must not add space.
                var eq = new LineEditor(h, options: o); Type(eq, "git --p");
                var eqQ = Pending(eq) with { ReplacementIndex = 4, ReplacementLength = 3, Items = [new("--porcelain=", "--porcelain=", "", CompletionResultType.ParameterName)] };
                eq.Apply(eqQ); Press(eq, Tab); State(eq, "git --porcelain=");

                var dir = new LineEditor(h, options: o); Type(dir, "cd f");
                var dirQ = Pending(dir) with { ReplacementIndex = 3, ReplacementLength = 1, Items = [new("foo", "foo", "", CompletionResultType.ProviderContainer)] };
                dir.Apply(dirQ); Press(dir, Tab); State(dir, @"cd foo\");

                var mid = new LineEditor(h, options: o); Type(mid, "git st --short"); Press(mid, 36); for (int i = 0; i < 6; i++) Press(mid, Right);
                var midQ = Pending(mid) with { ReplacementIndex = 4, ReplacementLength = 2, Items = [new("status", "status", "", CompletionResultType.ParameterValue)] };
                mid.Apply(midQ); Press(mid, Tab); State(mid, "git status --short", cursor: 11);

                var exec = new LineEditor(h, options: new EditorOptions { AutoAppendSpace = true, EnterBehaviorWhenSelected = EnterBehavior.ConfirmAndExecute });
                Type(exec, "Get-Ch"); exec.Apply(Pending(exec, "Get-ChildItem", "Get-Command"));
                Press(exec, Down); Press(exec, Enter); Check(exec.SubmittedLine == "Get-ChildItem", "ConfirmAndExecute added trailing space");
            });
            Run("TabBehavior Cycle, PageUp/PageDown, Ctrl+L clear screen, and SelectAll", () =>
            {
                var cycle = new LineEditor(h, options: new EditorOptions { TabBehavior = TabBehavior.Cycle });
                Type(cycle, "g"); cycle.Apply(Pending(cycle, "g1", "g2", "g3"));
                Press(cycle, Tab); State(cycle, "g1", true);
                Press(cycle, Tab); State(cycle, "g2", true);
                Press(cycle, Tab); State(cycle, "g3", true);
                Press(cycle, Tab); State(cycle, "g1", true);
                Press(cycle, Tab, shift: true); State(cycle, "g3", true);
                Press(cycle, Enter); State(cycle, "g3");
                var single = new LineEditor(h, options: new EditorOptions { TabBehavior = TabBehavior.Cycle });
                Type(single, "g"); single.Apply(Pending(single, "only")); Press(single, Tab); State(single, "only");

                // PageUp / PageDown across multi-page grid and history.
                var paged = Editor(h, "p");
                paged.Apply(Pending(paged, Enumerable.Range(0, 20).Select(i => $"p{i:D2}").ToArray()));
                paged.Menu.GridColumns = 2; paged.Menu.VisibleRows = 4; // 8 items per page
                Press(paged, 34); State(paged, "p08", true);
                Press(paged, 34); State(paged, "p16", true);
                Press(paged, 34); State(paged, "p19", true);
                paged.HandleKey(Key(34, ctrl: true), out _); State(paged, "p19", true);
                Press(paged, 33); State(paged, "p11", true);
                Press(paged, 33); State(paged, "p03", true);
                Press(paged, 33); State(paged, "p00", true);
                Press(paged, 33); State(paged, "p00", true);

                // Ctrl+L requests clear screen without mutating buffer or menu.
                Press(paged, 'L', true);
                Check(paged.TakeClearScreenRequest() && !paged.TakeClearScreenRequest(), "Ctrl+L did not toggle clear screen request once");
                State(paged, "p00", true);

                // SelectAll via KeyMap selects the entire buffer and cooperates with replacement/undo.
                var selOpts = new EditorOptions { KeyMap = new() { ["Ctrl+A"] = "SelectAll" } }; selOpts.Validate();
                var sel = new LineEditor(h, options: selOpts); Type(sel, "hello world");
                Press(sel, 'A', true); Check(sel.Buffer.SelectedText == "hello world" && sel.Buffer.Cursor == 11, "SelectAll did not select entire buffer");
                Type(sel, "!"); State(sel, "!");
                Press(sel, 'Z', true); Check(sel.Buffer.Text == "hello world" && sel.Buffer.SelectedText == "hello world", "Undo after SelectAll replace failed");
                Press(sel, 8); State(sel, "");
                Press(sel, 'Z', true); Check(sel.Buffer.Text == "hello world" && sel.Buffer.SelectedText == "hello world", "Undo after SelectAll Backspace failed");
            });
            Run("Isolated history, exact whitespace/backticks and multiline records", () =>
            {
                Check(HistoryStore.GetDefaultHistoryPath() == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSAutocomplete", "history.jsonl"), "unexpected default history");
                const string exact = "  echo `literal`  "; h.Add(exact); h.Add("first # note\nsecond");
                File.AppendAllText(file, JsonSerializer.Serialize("first # note\r\nsecond") + "\ninvalid json\n");
                var reload = new HistoryStore(file); Check(reload.Search("literal").Single() == exact, "changed command text");
                Check(reload.Search("first").Single() == "first # note\nsecond" && reload.Search("second").Single() == "first # note\nsecond", "offered a flattened command or a fragment");
            });
            return passed.ToArray();
        }
        finally { File.Delete(file); }
    }

    // The driver waits for the actual completer to start, not for a guessed delay.
    public static void CancelRunning(ManualResetEventSlim entered) => CancelOnSignal(entered.WaitHandle, null);
    public static void CancelOnSignal(WaitHandle entered, NativeAdapterSession? adapters, string command = "dotnet")
    {
        using var engine = new CompletionEngine(adapters: adapters);
        var driver = Task.Run(() =>
        {
            try
            {
                string first = command + " phase1a", second = command + " fresh";
                engine.Request(first, first.Length, 1);
                Check(entered.WaitOne(TimeSpan.FromSeconds(5)), "slow provider did not start");
                engine.Request(second, second.Length, 2);
            }
            finally { engine.SignalShutdown(); }
        });
        int published = 0;
        engine.RunHostLoop(_ => published++);
        driver.GetAwaiter().GetResult();
        Check(published == 0, "published a result after shutdown");
    }
}
