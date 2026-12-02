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
            Run("History identity is case-sensitive in recall, Ctrl+R and fast completion", () =>
            {
                const string lower = "git branch -d demo", upper = "git branch -D demo", query = "GIT BR";
                foreach (var policy in Enum.GetValues<HistoryDuplicates>())
                {
                    var o = new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, HistoryDuplicates=policy, NativeCompletion=false };
                    var store = new HistoryStore(path,o);
                    string[] executions = [lower,upper,upper,lower];
                    foreach (string command in executions) store.Add(command);
                    string[] expected = policy == HistoryDuplicates.None ? executions.Reverse().ToArray() : [lower,upper];
                    Check(store.RecallNewestFirst().SequenceEqual(expected), $"arrow recall identity: {policy}");
                    var e = new LineEditor(store,options:o,fast:new(store,o)); Type(e,query);
                    e.FlushRequest(_=>throw new Exception("unexpected native request"));
                    Check(e.Menu.Completions!.Items.Select(i=>i.CompletionText).SequenceEqual([lower,upper]), $"duplicate or lost fast edit: {policy}");
                    Press(e,'R',true); State(e,query);
                    Check(e.Menu.HistoryItems.SequenceEqual(expected), $"Ctrl+R lost original casing or repetition: {policy}");
                    Press(e,Down); Press(e,Down); State(e,upper,true); Press(e,Esc); State(e,query);
                }
            });
            Run("Ranked history matches and bounded prefix candidates keep newest original spellings", () =>
            {
                var o = new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, HistoryMatch=HistoryMatch.Fuzzy };
                var store = new HistoryStore(path,o);
                foreach (string s in new[]{"Ab-old","a..b","x ab","AB-old","ab-new","x ab","x a..b","miss"}) store.Add(s);
                string[] ranked = ["ab-new","AB-old","Ab-old","x ab","x a..b","a..b"];
                foreach (int limit in new[]{0,1,3,4,5,80})
                    Check(store.Search("aB",limit).SequenceEqual(ranked.Take(limit)), $"rank/dedup at limit {limit}");
                store.Add("probe oldest");
                for (int i=0; i<511; i++) store.Add($"unrelated {i}");
                Check(store.CompletionPrefixes("PROBE").SequenceEqual(["probe oldest"]), "missed 512th entry");
                store.Add("one more"); Check(store.CompletionPrefixes("PROBE").Count == 0, "scanned beyond 512 entries");
                for (int i=0; i<7; i++) store.Add($"probe {i}");
                Check(store.CompletionPrefixes("PROBE").SequenceEqual(Enumerable.Range(1,6).Reverse().Select(i=>$"probe {i}")), "fast candidate limit/order");
            });
            Run("Bounded history index survives policy changes, eviction, filtering and JSONL reload", () =>
            {
                string[] seed = ["\"old\"","\"B\"","bad-json","\"b\"","\"skip-old\"","\"B\"","null","\"line\\r\\nnext\""];
                File.WriteAllLines(path,seed); // This replay owns the temporary journal.
                var bytes = File.ReadAllBytes(path);
                var store = new HistoryStore(path,Options("""{"HistoryDuplicates":"None"}"""));
                void Expect(params string[] items) => Check(store.RecallNewestFirst().SequenceEqual(items), "wrong retained history: " + string.Join(" | ",items));
                Expect("line\nnext","B","skip-old","b","B","old");
                var all = Options("""{"HistoryDuplicates":"All","MaxHistory":3,"SkipCommands":["^skip"]}""");
                store.SetPolicy(all); Expect("line\nnext","B","b");
                Check(File.ReadAllBytes(path).SequenceEqual(bytes),"loading or changing retention rewrote the journal");
                foreach (string s in new[]{"b","b","new","B","skip-new"}) store.Add(s);
                Expect("B","new","b");
                Check(File.ReadAllLines(path).SequenceEqual(seed.Concat(["\"b\"","\"new\"","\"B\""])),"moved vs consecutive repeat append semantics");
                Check(new HistoryStore(path,all).RecallNewestFirst().SequenceEqual(store.RecallNewestFirst()),"reload order changed");
                store.SetPolicy(Options("""{"HistoryDuplicates":"All","MaxHistory":2,"SkipCommands":["^new$"]}""")); Expect("B","b");
                store.SetPolicy(Options("""{"HistoryDuplicates":"All","MaxHistory":1}""")); Expect("B");
                store.Add("new"); Expect("new"); store.Add("b"); Expect("b"); // Reinsert both a filtered and a trimmed node.
                bytes = File.ReadAllBytes(path);
                store.SetPolicy(Options("""{"HistoryMode":"MemoryOnly","HistoryDuplicates":"All"}""")); Expect();
                store.Add("b"); store.Add("private");
                store.SetPolicy(Options("""{"HistoryMode":"MemoryOnly","HistoryDuplicates":"None"}"""));
                store.Add("private"); Expect("private","private","b");
                store.SetPolicy(all); Expect("b","new","B");
                Check(File.ReadAllBytes(path).SequenceEqual(bytes),"memory-only records or policy changes reached disk");
            });
            return passed.ToArray();
        }
        finally { File.Delete(path); }
    }
}
