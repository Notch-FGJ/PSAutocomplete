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
            });
            return passed.ToArray();
        }
        finally { File.Delete(path); }
    }
}
