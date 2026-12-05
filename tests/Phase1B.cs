using System.Runtime.InteropServices;
using System.Text;
using static PSAutocomplete.Tests.Phase1A;

namespace PSAutocomplete.Tests;

public static class Phase1B
{
    private sealed class Clipboard(string? text = null) : ITextClipboard
    {
        public string? Text = text;
        public bool Writable = true;
        public string? Read() => Text;
        public bool Write(string value) { if (Writable) Text = value; return Writable; }
    }
    public static string ReadFixture(string path, bool vt, string paste) =>
        Reader.ReadInteractiveLine(new HistoryStore(path), vt, new Clipboard(paste));

    // Ctrl+V from the ConPTY driver samples the live caret on the input thread, without
    // moving it, querying the terminal over stdin or reading the system clipboard.
    private sealed class ResizeProbe(string prompt, string draft, int width) : ITextClipboard
    {
        public bool Sampled;
        public bool Write(string value) => false;
        public string? Read() { Inspect(true); Sampled=true; return null; }
        public void Inspect(bool editing)
        {
            Check(Console.WindowWidth == width,"Resize checkpoint reached at wrong width");
            int left=Console.WindowLeft, top=Console.WindowTop;
            string screen=ConsoleModeScope.ReadCells(left,top,width,Console.WindowHeight) ?? throw new Exception("Cannot read fixture screen");
            int start=screen.IndexOf(prompt,StringComparison.Ordinal);
            Check(start>=0,"Resize erased the host prompt");
            int end=start+prompt.Length, baseRow=end/width;
            var layout=new InputLayout(draft,end%width,width);
            for(int i=0; i<layout.Rows.Count; i++)
            {
                var r=layout.Rows[i]; string shown=(r.HasPrompt?" >> ":"")+draft[r.Start..r.End];
                Check(screen.AsSpan((baseRow+i)*width+r.Column).StartsWith(shown,StringComparison.Ordinal),"Draft misplaced after resize");
            }
            var (r0,c0)=editing ? layout.Position(draft.Length-2) : (layout.Rows.Count,0);
            Check(Console.GetCursorPosition()==(left+c0,top+baseRow+r0),"Misplaced hardware caret after resize");
        }
    }
    public static void ReadResizeFixture(bool grow)
    {
        Console.Clear();
        string prompt="START|"+new string('p',48)+"|P4_PROMPT_END"; // 68 cells, including color-free suffix
        Console.Write("\x1b[34m"+prompt+"\x1b[0m");
        string draft=grow ? "first _END\nsecondZXY" : "draftZXY"; // Repeat the short prompt tail inside the draft.
        var probe=new ResizeProbe(prompt,draft,grow?120:32);
        var options=new EditorOptions { HistoryMode=HistoryMode.Disabled, NativeCompletion=false };
        string submitted=Reader.ReadInteractiveLine(new HistoryStore(options:options), vtInput:grow, clipboard:probe, options:options);
        Check(probe.Sampled && submitted==draft,"Resize changed submitted text or skipped live check");
        probe.Inspect(false);
    }

    public static void ReadUxFixture()
    {
        Console.Clear();
        Console.Write("OLD_SCROLL_NOISE_1\r\nOLD_SCROLL_NOISE_2\r\n");
        Console.Write("\x1b[34mUX_PROMPT>\x1b[0m ");
        var options = new EditorOptions { HistoryMode = HistoryMode.MemoryOnly, NativeCompletion = false, SpecCompletion = false, HistoryCompletion = false };
        var store = new HistoryStore(options: options);
        store.Add("echo inline-ghost-works");
        string submitted = Reader.ReadInteractiveLine(store, vtInput: true, options: options);
        Check(submitted == "echo inline-ghost-works", $"Inline/ClearScreen returned: [{submitted}]");
        var v = ConsoleModeScope.View();
        string screen = ConsoleModeScope.ReadCells(v.Left, v.Top, v.Width, v.Height) ?? throw new Exception("Cannot read UX fixture screen");
        string row0 = screen[..v.Width].TrimEnd();
        Check(row0.StartsWith("UX_PROMPT> echo inline-ghost-works", StringComparison.Ordinal), $"Ctrl+L did not pin prompt at row 0: [{row0}]");
        Check(!screen.Contains("OLD_SCROLL_NOISE", StringComparison.Ordinal), "Ctrl+L left prior scroll noise visible");
    }

    // Observe the SAME read without injecting a key to force a repaint. Only stable,
    // correct cells + caret release the driver to perform the next real resize/edit.
    private sealed class DragProbe(string ack, string prompt, string variant)
    {
        internal const string Prompt = @"PS E:\Projects\PSAutocomplete> ";
        internal const string Previous = Prompt + "Import-Module ./bin/Release/PSAutocomplete/PSAutocomplete.psd1";
        internal const string Before = "把光标移到草稿中间, ", After = "缩窄窗口再放宽";
        // Change exactly one synthetic prompt cell, without moving the caret. This makes
        // temporary loss of the *current* tail reproducible; the older identical prompt
        // remains present throughout. No interactive host or real prompt is modified.
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern bool WriteConsoleOutputCharacterW(nint h, in char ch, uint count, ConsoleCoord at, out uint written);
        [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int kind);
        private bool _masked;
        private void Mark(int w, bool masked)
        {
            var v=ConsoleModeScope.View();
            int pos=((Previous.Length+w-1)/w)*w+Prompt.IndexOf('>');
            char ch=masked ? '#' : '>';
            Check(WriteConsoleOutputCharacterW(GetStdHandle(-11),in ch,1,new((short)(v.Left+pos%w),(short)(v.Top+pos/w)),out uint n) && n==1,"Could not mark disposable prompt cell");
            _masked=masked;
        }
        internal void Watch()
        {
            int step=0;
            foreach (var (width, insert) in new[]{(120,""),(19,""),(8,""),(8,"对照"),(36,"对照"),(114,"对照")})
            {
                long deadline=Environment.TickCount64+5000;
                while (true)
                {
                    try { Inspect(width,insert,false); break; }
                    catch (Exception ex) when (ex is InvalidOperationException)
                    {
                        if (Environment.TickCount64>=deadline) { File.WriteAllText(ack+"error",ex.Message); throw; }
                        Thread.Sleep(12);
                    }
                }
                step++;
                if (variant=="lost" && step is 1 or 4) Mark(width,step==1);
                File.WriteAllText(ack+step, "");
            }
        }
        internal void Inspect(int w, string insert, bool submitted)
        {
            var v=ConsoleModeScope.View();
            if (v.Width!=w) throw new InvalidOperationException($"Expected {w} columns, got {v.Width}");
            int h=v.Height, left=v.Left, top=v.Top;
            string cells=ConsoleModeScope.ReadCells(left,top,w,h) ?? throw new InvalidOperationException("Cannot read drag fixture screen");
            int start=cells.IndexOf(Previous,StringComparison.Ordinal);
            if (start<0) throw new InvalidOperationException($"Drag {w} cols misplaced prior host output; caret={v.Col},{v.Row}; cells=[{cells.TrimEnd()}]");
            int p=((start+Previous.Length+w-1)/w)*w, wantCaret=-1;
            string display=(_masked ? prompt.Replace('>','#') : prompt)+Before+insert+After;
            var expected=Enumerable.Repeat(' ',cells.Length).ToArray();
            Previous.CopyTo(0,expected,start,Previous.Length);
            // Independent cell oracle for these ASCII + double-cell BMP characters.
            for(int i=0;i<display.Length;i++)
            {
                char c=display[i]; bool wide=c>127;
                if (wide && p%w==w-1) p++;
                if (i==display.Length-After.Length) wantCaret=p;
                expected[p++]=c; if(wide) expected[p++]='\0';
            }
            if (variant=="panel" && !submitted && w>=12)
            {
                int menu=(p/w+1)*w;
                if (!cells.AsSpan(menu,w).Contains("History",StringComparison.Ordinal)) throw new InvalidOperationException($"Missing reflowed history panel at {w} columns");
                cells.AsSpan(menu,w).CopyTo(expected.AsSpan(menu)); // Only this one known header row is exempt from the blank-tail check.
            }
            for(int i=start;i<cells.Length;i++)
                if (expected[i]!='\0' && expected[i]!=cells[i]) throw new InvalidOperationException($"Drag {w} cols, cell {i%w},{i/w}: expected {(int)expected[i]}, got {(int)cells[i]}");
            if(submitted) wantCaret=(p/w+1)*w;
            if (v.Col!=wantCaret%w || v.Row!=wantCaret/w) throw new InvalidOperationException($"Drag at {w} columns misplaced the hardware caret");
        }
    }
    public static void ReadDragFixture(string ack, string variant)
    {
        string prompt=DragProbe.Prompt+(variant=="wide" ? "中> " : "");
        Console.Clear(); Console.WriteLine(DragProbe.Previous); Console.Write(prompt);
        var probe=new DragProbe(ack,prompt,variant);
        var o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, NativeCompletion=false, SpecCompletion=false, HistoryCompletion=false, ShowHints=false };
        var watch=Task.Run(probe.Watch); File.WriteAllText(ack+"ready", "");
        string line=Reader.ReadInteractiveLine(new HistoryStore(options:o),options:o);
        watch.GetAwaiter().GetResult();
        Check(line==DragProbe.Before+"对照"+DragProbe.After,"Round-trip drag changed submitted text");
        probe.Inspect(114,"对照",true); File.WriteAllText(ack+"done", "");
    }

    public static string[] Replay()
    {
        string path = Path.GetTempFileName();
        try
        {
            var h = new HistoryStore(path);
            var passed = new List<string>();
            void Run(string name, Action test) { test(); passed.Add(name); }
            Run("Word keys, grouped undo, redo invalidation", () =>
            {
                var e = Editor(h, "foo bar"); Press(e, 8, true); State(e, "foo ");
                Press(e, 'Z', true); State(e, "foo bar"); Press(e, 'Y', true); State(e, "foo ");
                Press(e, 'Z', true); Press(e, 36); Press(e, 46, true); State(e, "bar", cursor: 0);
                Press(e, 'Y', true); State(e, "bar", cursor: 0); Press(e, 'Z', true); State(e, "foo bar", cursor: 0);
                var word = Editor(h, "hello"); Press(word, 'Z', true); State(word, ""); Press(word, 'Y', true); State(word, "hello");
                Press(word, Esc); Press(word, Esc); Press(word, 'Z', true); State(word, "hello");
            });
            Run("Empty-line Up/Down recalls inline, with native ends and one-Enter submit", () =>
            {
                void Inline(LineEditor e, string s)
                {
                    State(e, s);
                    Check(e.Menu.Mode == MenuMode.Hidden && !e.AwaitingCompletion, "inline recall opened a panel or requested completion");
                }
                var empty = Editor(h, ""); Press(empty, Up); Inline(empty, ""); Press(empty, Down); Inline(empty, "");
                // More than one panel's search limit; recall is over the retained history.
                File.AppendAllLines(path, Enumerable.Range(0, 82).Select(i => $"\"entry-{i}\""));
                var store = new HistoryStore(path); store.Add("last\nline");
                var e = Editor(store, ""); Press(e, Up); Inline(e, "last\nline");
                for (int i = 81; i >= 0; i--) { Press(e, Up); Inline(e, $"entry-{i}"); }
                Press(e, Up); Inline(e, "entry-0");
                for (int i = 1; i <= 81; i++) { Press(e, Down); Inline(e, $"entry-{i}"); }
                Press(e, Down); Inline(e, "last\nline"); Press(e, Down); Inline(e, ""); Press(e, Down); Inline(e, "");
                Press(e, Up); Press(e, Esc); Inline(e, ""); Press(e, Up); Press(e, Enter);
                Check(e.SubmittedLine == "last\nline", "inline recall required a second Enter");
                var edited = Editor(store, ""); Press(edited, Up); Press(edited, Up); Type(edited, "!");
                Check(Pending(edited).InputText == "entry-81!", "editing did not take over inline history");
                Press(edited, Up); State(edited, "entry-81!"); Check(edited.Menu.Mode == MenuMode.HistoryList, "nonempty Up did not use filtered history");
                foreach (string s in new[] { "alpha", "Alpha", "bravo", "alpha", "charlie" }) store.Add(s);
                var duplicates = Editor(store, "");
                foreach (string expected in new[] { "charlie", "alpha", "bravo", "Alpha", "last\nline" }) { Press(duplicates, Up); Inline(duplicates, expected); }
            });
            Run("History panel closes on editing to empty, but empty Ctrl+R and nonempty zero hits stay open", () =>
            {
                h.Add("panel test"); var e = Editor(h, "x"); var old = Pending(e, "xyz"); Press(e, 'R', true); Type(e, "!");
                Check(e.Menu.Mode == MenuMode.HistoryList && e.Menu.HistoryItems.Count == 0, "nonempty miss closed history");
                Press(e, 8); Press(e, 8); State(e, "");
                Check(e.Menu.Mode == MenuMode.Hidden && !e.AwaitingCompletion && !e.Apply(old), "cleared panel remained open or accepted a late result");
                Press(e, 'R', true); State(e, ""); Check(e.Menu.Mode == MenuMode.HistoryList, "explicit empty search was suppressed");
                Press(e, Down); State(e, "panel test", true); Press(e, 'U', true); State(e, "");
                Check(e.Menu.Mode == MenuMode.Hidden, "Ctrl+U on preview left empty history open");
                Type(e, " "); Press(e, 'R', true); Type(e, " "); Press(e, 8); State(e, " ");
                Check(e.Menu.Mode == MenuMode.HistoryList, "a literal space was treated as an empty buffer");
            });
            Run("History edits, literal spaces, undo after preview/confirmation", () =>
            {
                h.Add("hello"); h.Add("hello2"); h.Add("hello23");
                var e = Editor(h, "hello"); Press(e, 'R', true); Type(e, " ");
                Check(e.Menu.Mode == MenuMode.HistoryList && e.Menu.HistoryItems.Count == 0, "ignored literal space");
                Press(e, 'Z', true); State(e, "hello"); Press(e, Down); Type(e, "X"); State(e, "hello23X");
                Press(e, Esc); State(e, "hello23X"); Press(e, 'Z', true); State(e, "hello");
                Press(e, 'R', true); Press(e, Down); Press(e, Tab); State(e, "hello23");
                Press(e, 'Z', true); State(e, "hello"); Press(e, 'Y', true); State(e, "hello23");
            });
            Run("Shift+Enter/Ctrl+J, logical lines, vertical columns and multiline recall", () =>
            {
                var e = Editor(h, "界a"); Press(e, Enter, shift:true); Type(e, "abc"); Press(e, 'J', true); Type(e, "z");
                const string all = "界a\nabc\nz"; State(e, all); Press(e, Up); State(e, all, cursor:4);
                Press(e, 35); Press(e, Up); State(e, all, cursor:2); Press(e, Down); State(e, all, cursor:6);
                Press(e, 'A', true); Press(e, Down, shift:true); Check(e.Buffer.SelectedText == "界a\n", "vertical selection");
                Press(e, Left); State(e, all, cursor:0); Press(e, Enter); Check(e.SubmittedLine == all, "multiline was split");
                h.Add(all); var recall = Editor(new HistoryStore(path), "abc"); Press(recall, 'R', true); Press(recall, Down); State(recall, all, true);
                Press(recall, Esc); State(recall, "abc");
            });
            Run("Selection copy/cut/replace, safe literal paste, null/busy clipboard", () =>
            {
                var clip = new Clipboard(); var e = new LineEditor(h, clip); Type(e, "ok😀");
                Press(e, Left, shift:true); Check(e.Buffer.SelectedText == "😀", "selected half a surrogate pair");
                Press(e, 'C', true); State(e, "ok😀", cursor:2); Check(clip.Text == "😀" && !e.Buffer.HasSelection, "copy canceled or altered input");
                Press(e, Right, shift:true); clip.Writable = false; Press(e, 'X', true); Check(e.Buffer.HasSelection, "busy clipboard discarded selection");
                clip.Writable = true; Press(e, 'X', true); State(e, "ok"); Press(e, 'Z', true); Check(e.Buffer.SelectedText == "😀", "undo did not restore selection");
                clip.Text = "a\r\nb\t中\x03"; Press(e, 'V', true); State(e, "oka\nb\t中");
                Press(e, 'Z', true); Check(e.Buffer.Text == "ok😀" && e.Buffer.SelectedText == "😀", "paste wasn't one edit");
                clip.Text = null; Press(e, 'V', true); Check(e.Buffer.HasSelection, "empty clipboard erased selection");
                Type(e, "!"); State(e, "ok!"); Press(e, 'C', true); Check(e.Canceled, "unselected Ctrl+C no longer cancels");
            });
            Run("Whole-grapheme Backspace/Delete, navigation, selection and undo", () =>
            {
                foreach (string g in new[]{"👨‍👩‍👧‍👦", "👩🏽‍💻", "👍🏽", "🇨🇳", "1\uFE0F\u20E3", "✈\uFE0F", "e\u0301"})
                {
                    string line="A"+g+"B"; int end=line.Length-1;
                    var clip=new Clipboard(); var e=new LineEditor(h,clip); Type(e,line); Press(e,Left);
                    Press(e,8); State(e,"AB",cursor:1); Press(e,'Z',true); State(e,line,cursor:end);
                    Press(e,Left); State(e,line,cursor:1); Press(e,46); State(e,"AB",cursor:1);
                    Press(e,'Z',true); State(e,line,cursor:1); Press(e,'Y',true); State(e,"AB",cursor:1);
                    Press(e,'Z',true); Press(e,Right,shift:true); Check(e.Buffer.SelectedText==g,"Shift+Right split "+g);
                    Press(e,'X',true); State(e,"AB",cursor:1); Check(clip.Text==g,"Cut split "+g);
                    Press(e,'Z',true); Check(e.Buffer.SelectedText==g && e.Buffer.Cursor==end,"Undo lost selection");
                    Press(e,Right); Press(e,Left,shift:true); Check(e.Buffer.SelectedText==g && e.Buffer.Cursor==1,"Shift+Left split "+g);
                    Type(e,"!"); State(e,"A!B",cursor:2);
                }
                var flags=Editor(h,"🇨🇳🇯🇵🇺"); Press(flags,8); State(flags,"🇨🇳🇯🇵"); Press(flags,8); State(flags,"🇨🇳");
            });
            Run("Edits which join graphemes, word/vertical endpoints and exact UTF-16 completion ranges", () =>
            {
                var e=Editor(h,"👩👧!"); Press(e,36); Press(e,Right); Type(e,"\u200D");
                State(e,"👩‍👧!",cursor:"👩‍👧".Length); Type(e,"x"); State(e,"👩‍👧x!",cursor:"👩‍👧x".Length);
                e=Editor(h,"🇨-🇳!"); Press(e,36); Press(e,Right); Press(e,46); State(e,"🇨🇳!",cursor:4);
                Press(e,8); State(e,"!",cursor:0); Press(e,'Z',true); Press(e,'Z',true); State(e,"🇨-🇳!",cursor:2);
                const string word="x.\u0301y"; e=Editor(h,word); Press(e,Left,ctrl:true); State(e,word,cursor:3);
                Press(e,36); Press(e,Right,ctrl:true); State(e,word,cursor:3); Press(e,8,ctrl:true); State(e,"y",cursor:0);
                Press(e,'Z',true); Press(e,36); Press(e,46,ctrl:true); State(e,"y",cursor:0);
                e=Editor(h,"ab\n👍🏽x"); Press(e,'A',true); Press(e,35); Press(e,Down,shift:true);
                Check(e.Buffer.Cursor is 3 or 7,"Vertical selection ended inside a grapheme");
                // A provider may intentionally replace just the modifier. Keep its scalar-safe UTF-16 range exact.
                e=Editor(h,"A👍🏽B"); Press(e,Left); var snap=Pending(e,"🏻") with {ReplacementIndex=3, ReplacementLength=2};
                Check(snap.Cursor==5 && e.Apply(snap),"Completion did not receive the original UTF-16 offset");
                Press(e,Down); State(e,"A👍🏻B",true,5); Press(e,Esc); State(e,"A👍🏽B",cursor:5);
            });
            Run("Physical layout: logical continuation prompts, cursor, soft wraps and selection", () =>
            {
                static string RowText(InputLayout l, int i, string s, int a = 0, int b = 0)
                {
                    var sb = new StringBuilder(); int token = 0;
                    l.AppendRow(sb, i, new(s), ref token, a, b); return sb.ToString();
                }
                const string s = "ab中\n\t😀z\n"; var l = new InputLayout(s, 4, 8);
                Check(l.Rows.Count == 4 && l.Position(4) == (1,4) && l.Position(5) == (2,0) &&
                      l.Position(7) == (2,2) && l.Position(s.Length) == (3,4), "cursor ignored continuation or wrapped tab");
                Check(!RowText(l, 0, s).Contains(" >> ") && RowText(l, 1, s).StartsWith(" >> ") &&
                      !RowText(l, 1, s).Contains('\t') && RowText(l, 3, s).StartsWith(" >> "), "missing or misplaced prompt");
                string wrapped = RowText(l, 2, s, 5, 7);
                Check(!wrapped.Contains(" >> ") && wrapped.Contains("\x1b[7m😀"), "soft wrap got a prompt or lost selection");
                const string blanks = "\n\n界"; var lines = new InputLayout(blanks, 0, 12);
                string selected = RowText(lines, 2, blanks, 0, blanks.Length);
                Check(lines.Position(1) == (1,4) && lines.Position(3) == (2,6) && RowText(lines, 1, blanks).StartsWith(" >> ") &&
                      selected.StartsWith(" >> ") && selected.Contains("\x1b[7m界"), "blank continuation or selected wide text");
                var narrow = new InputLayout(blanks, 0, 3);
                Check(narrow.Position(3) == (2,2) && !RowText(narrow, 2, blanks).Contains(" >> "), "prompt crowded out narrow input");
                Check(new InputLayout("界", 7, 8).Position(1) == (1,2), "wide glyph crossed right margin");
                Check(new InputLayout("abcd", 0, 4).Position(4) == (1,0), "exact margin wrap");
                Check(TextWidth.SingleLine("a\n\tb") == "a ↵  b", "history row spilled into the grid");
            });
            Run("VT bracket boundaries across reads, control data, typed Escape, modified keys", () =>
            {
                var e = Editor(h, "q"); var vt = new VtInputDecoder(e);
                void Feed(string s) { foreach (char c in s) vt.Feed(Key(0,c),out _); }
                Feed("\x1b[200"); Feed("~a\r\nb\t\x03"); Feed("\x1b[20"); State(e,"q");
                Feed("1~"); State(e,"qa\nb\t"); Feed("\x1a"); State(e,"q"); Feed("\x19"); State(e,"qa\nb\t");
                Feed("\x1b[13;2uZ"); State(e,"qa\nb\t\nZ"); Feed("\x1b[1;2D"); Check(e.Buffer.SelectedText == "Z", "VT shift-left");
                Feed("!\x1b[3;5~"); State(e,"qa\nb\t\n!");
                var newline = Editor(h, "a"); vt = new(newline); Feed("\nb\x1b[13;2uc"); State(newline, "a\nb\nc");
                Feed("\r"); Check(newline.SubmittedLine == "a\nb\nc", "VT LF and CR were conflated");
                var back = Editor(h, "orig"); vt = new(back); back.Apply(Pending(back,"one","two","three"));
                Feed("\x1b[Z"); State(back,"three",true); Feed("\x1b[9;2u"); State(back,"two",true);
                Feed("\x1b[13;5u\x1b[13;3u\x1b\r"); State(back,"two",true); // Explicit modified Enter never confirms.
                var query = Editor(h, "hello"); vt = new(query); Feed("\x12\x1b[B"); State(query,"hello23",true);
                Feed("\x1bQ"); State(query,"helloQ"); // two branches: standalone Escape, then a new edit
                var delayed = Editor(h, "draft"); vt = new(delayed); Feed("\x1b");
                Check(vt.FinishLoneEscape(Environment.TickCount64 + 50), "standalone Esc got stuck");
                Feed("[200~A\rB\x1b[201~"); State(delayed, "draftA\nB");
                var batch = "ab\rnext".Select(c => new InputRecord { EventType = 1, KeyEvent = Key(0,c) }).ToArray();
                Check(ConsoleModeScope.ReadablePrefix(batch, true) == 3, "prefetched beyond VT Enter");
            });
            Run("VT Esc + bracketed text vs control reports and delayed paste", () =>
            {
                var e = Editor(h,"d"); var vt = new VtInputDecoder(e);
                void Feed(string s) { foreach(char c in s) vt.Feed(Key(0,c), out _); }
                e.Apply(Pending(e,"draft")); Press(e,Down); State(e,"draft",true);
                Feed("\x1b[i"); Feed("nt]$x"); State(e,"d[int]$x"); // Escape restores the draft BEFORE typing.
                foreach(string token in new[]{"[int]","[string]","[uint]","[200]","[]","[bool[]]"})
                {
                    e=Editor(h,""); vt=new(e); Feed("\x1b"+token); State(e,token);
                    e=Editor(h,""); vt=new(e); Feed("\x1b"); vt.FinishLoneEscape(Environment.TickCount64+80); Feed(token); State(e,token);
                }
                e=Editor(h,""); vt=new(e); Feed("\x1b[?777h\x1b[13;2:3u\x1b[15~\x1b[I\x1b[O"); State(e,"");
                Feed("\x1b[ifoo "); State(e,"foo "); Feed("\x1b[ax\r"); Check(e.SubmittedLine=="foo x", "lost printable suffix or submitted extra report bytes");
                e=Editor(h,""); vt=new(e); Feed("\x1b[2\x7f"); State(e,"["); Feed("\x1b[\r"); Check(e.SubmittedLine=="[[","dangling [ swallowed the real Enter");
                foreach(int split in Enumerable.Range(1,5))
                {
                    e=Editor(h,"draft"); vt=new(e); const string frame="\x1b[200~one\r\ntwo\x1b[201~";
                    Feed(frame[..split]); vt.FinishLoneEscape(Environment.TickCount64+80); Feed(frame[split..]); State(e,"draftone\ntwo");
                }
                var opts=new EditorOptions { KeyMap=new(){["Escape"]="AcceptLine"} }; opts.Validate();
                e=new(h,options:opts); vt=new(e); Feed("q\x1b[int]"); State(e,"q[int]");
                // VT PageUp/PageDown, Alt+Backspace, and Alt+F.
                var nav = Editor(h, "p"); vt = new(nav);
                nav.Apply(Pending(nav, Enumerable.Range(0, 10).Select(i => $"p{i}").ToArray()));
                nav.Menu.GridColumns = 1; nav.Menu.VisibleRows = 4;
                Feed("\x1b[6~"); State(nav, "p4", true);
                Feed("\x1b[5~"); State(nav, "p0", true);
                Feed("\x1b\x7f"); State(nav, ""); // Alt+Backspace takes over and deletes word backward.
                var alt = Editor(h, "one two"); vt = new(alt); Feed("\x1b\b"); State(alt, "one ");
                var hist = new HistoryStore(path, new EditorOptions { HistoryMode = HistoryMode.MemoryOnly });
                hist.Add("git status --short");
                var sug = new LineEditor(hist); vt = new(sug); Type(sug, "git st");
                Feed("\u001bf"); State(sug, "git status");
                Feed("\u001bf"); State(sug, "git status --short");
            });
            return passed.ToArray();
        }
        finally { File.Delete(path); }
    }
}
