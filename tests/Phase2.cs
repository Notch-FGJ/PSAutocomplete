using System.Management.Automation;
using System.Text.Json;
using static PSAutocomplete.Tests.Phase1A;

namespace PSAutocomplete.Tests;

public static class Phase2
{
    private static EditorOptions Options(string json)
    {
        var session = new EditorSession(); session.Configure(json); return session.Options;
    }
    public static string[] Replay()
    {
        string path = Path.GetTempFileName();
        try
        {
            var h = new HistoryStore(path); h.Add("go old"); h.Add("go recent");
            var passed = new List<string>();
            void Run(string name, Action test) { test(); passed.Add(name); }
            Run("Key overrides and highlighted-only navigation, commit vs execute", () =>
            {
                var options = Options("""{"KeyMap":{"Ctrl+G":"History","Ctrl+R":"Ignore"},"LiveInsertOnNavigate":false,"EnterBehaviorWhenSelected":"ExecuteHistoryOnly"}""");
                var e = new LineEditor(h, options:options); Type(e,"go"); e.Apply(Pending(e,"gone","going"));
                Press(e,'R',true); Check(e.Menu.Mode == MenuMode.CompletionGrid,"disabled key still activated");
                Press(e,Down); State(e,"go",true); Press(e,Enter); State(e,"gone");
                var hist = new LineEditor(h,options:options); Type(hist,"go"); Press(hist,'G',true); Press(hist,Down);
                State(hist,"go",true); Press(hist,Enter); Check(hist.SubmittedLine == "go recent","history-only execution");
                var x = new LineEditor(h,options:Options("""{"EnterBehaviorWhenSelected":"ConfirmAndExecute","AutoAppendDirectorySeparator":false}"""));
                Type(x,"a"); var q = Pending(x); var dir = new CompletionItem("abc","abc","tip",CompletionResultType.ProviderContainer);
                x.Apply(q with {Items=[dir]}); Press(x,Down); State(x,"abc",true); Press(x,Enter); Check(x.SubmittedLine == "abc","execute/dir policy");
                var alt = new LineEditor(h,options:Options("""{"KeyMap":{"Alt+G":"History","Ctrl+Alt+M":"History"}}""")); var vt = new VtInputDecoder(alt);
                foreach (char c in "go\x1bg") vt.Feed(Key(0,c),out _);
                Check(alt.Menu.Mode == MenuMode.HistoryList && alt.Buffer.Text == "go", "legacy VT Alt binding was split into Esc/text");
                foreach (char c in "\x1b\r") vt.Feed(Key(0,c),out _);
                Check(!alt.Finished && alt.Menu.Mode != MenuMode.HistoryList, "legacy ESC CR ignored the bound Ctrl+Alt+M alias");
                var stale = new LineEditor(h,options:options); Type(stale,"a"); stale.Apply(Pending(stale,"abc")); Type(stale,"b"); Press(stale,Tab); State(stale,"ab");
            });
            Run("Stacked sections, focus, hints, colors, glyphs, row/column caps", () =>
            {
                var options = Options("""{"Theme":"Terminal16","Colors":{"Command":"#112233"},"LayoutMode":"StackedSections","GlyphMode":"Ascii","MaxColumns":1,"MaxColumnWidth":8,"MaxRows":4,"ShowHints":false,"ShowTooltips":false}""");
                var e = new LineEditor(h,options:options); Type(e,"go"); var q = Pending(e,"long-completion","second");
                e.Apply(q); var renderer = new TerminalRenderer(options,h);
                string Draw(int rows = 7) => string.Join('\n',renderer.BuildMenuLines(e.Menu,false,50,30,rows,e.FilterText,e.ShowSecondaryHistory));
                string grid = Draw(); Check(grid.IndexOf("History",StringComparison.Ordinal) >= 0 && grid.IndexOf("Completions",StringComparison.Ordinal) > grid.IndexOf("History",StringComparison.Ordinal),"stacked order");
                Check(e.Menu.GridColumns == 1 && e.Menu.VisibleRows <= 4 && grid.Contains("long-...") && grid.All(char.IsAscii) && !grid.Contains("select"),"glyphs, sizes or hints");
                Check(grid.Contains("\x1b[38;2;17;34;51m") && grid.Contains("\x1b[95m"),"theme not used by panel");
                int t = 0; Check(new SyntaxHighlighter("Get-Item", options.Palette).At(0,ref t) == "\x1b[38;2;17;34;51m","syntax theme ignored");
                Press(e,'R',true); Press(e,Down); string list=Draw(5);
                Check(list.Contains("Completions") && list.Contains(" > go recent") && e.Menu.GridColumns == 1 && e.Menu.GetSelectedHistory() == "go recent", "passive grid stole history focus");
                Type(e,"X"); Check(!Draw().Contains("Completions"), "stale passive grid after edit");
            });
            Run("History filtering before persistence, memory-only/disabled, limits, dedup and fuzzy lookup", () =>
            {
                var o = Options("""{"MaxHistory":3,"SkipCommands":["^skip"],"MemoryOnlyCommands":["private"],"HistoryDuplicates":"All","HistoryMatch":"Fuzzy"}""");
                var store = new HistoryStore(path,o); store.Add("skip secret"); store.Add("write-public"); store.Add("my private"); store.Add("write-public"); store.Add("line\ncommand");
                Check(store.RecallNewestFirst().SequenceEqual(new[]{"line\ncommand","write-public","my private"}),"history cap/order/duplicate");
                Check(store.Search("wbc").Single() == "write-public" && !store.Search("skip").Any(),"history matching/filter");
                var disk = File.ReadLines(path).Select(l=>JsonSerializer.Deserialize<string>(l)).ToList();
                Check(!disk.Contains("my private") && !disk.Contains("skip secret") && disk[^1] == "line\ncommand","filtered value reached disk");
                long size = new FileInfo(path).Length; var memory = Options("""{"HistoryMode":"MemoryOnly"}"""); store.SetPolicy(memory);
                Check(store.Search("").Count == 0,"memory mode read disk"); store.Add("memory"); Check(store.Search("").Single() == "memory","memory-only did not recall");
                store.SetPolicy(Options("""{"HistoryMode":"Disabled"}""")); store.Add("off"); Check(store.Search("").Count == 0 && new FileInfo(path).Length == size,"disabled or memory mode wrote disk");
            });
            return passed.ToArray();
        }
        finally { File.Delete(path); }
    }
}
