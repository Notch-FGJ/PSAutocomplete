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
                var hintOpts = Options("""{"EnterBehaviorWhenSelected":"ExecuteHistoryOnly"}""");
                var hintEd = new LineEditor(h,options:hintOpts); Type(hintEd,"go");
                var hintQ = Pending(hintEd) with { Items=[new("gone","gone","",CompletionResultType.Command),new("go recent","go recent","History",CompletionResultType.History,new(0,2))] };
                hintEd.Apply(hintQ); var hintRenderer = new TerminalRenderer(hintOpts,h);
                Press(hintEd,Down); string cmdHeader = TextWidth.WithoutSgr(hintRenderer.BuildMenuLines(hintEd.Menu,false,100,30,6,hintEd.FilterText,false)[0]);
                Check(cmdHeader.Contains("Tab/Enter confirm"),"ExecuteHistoryOnly dropped Enter confirm for regular completion");
                Press(hintEd,Right); string histHeader = TextWidth.WithoutSgr(hintRenderer.BuildMenuLines(hintEd.Menu,false,100,30,6,hintEd.FilterText,false)[0]);
                Check(histHeader.Contains("Tab confirm / Enter run"),"ExecuteHistoryOnly missed Enter run for history item");
                var execOpts = Options("""{"EnterBehaviorWhenSelected":"ConfirmAndExecute"}""");
                var execEd = new LineEditor(h,options:execOpts); Type(execEd,"go"); execEd.Apply(Pending(execEd,"gone"));
                Press(execEd,Down); string execHeader = TextWidth.WithoutSgr(new TerminalRenderer(execOpts,h).BuildMenuLines(execEd.Menu,false,100,30,6,execEd.FilterText,false)[0]);
                Check(execHeader.Contains("Tab confirm / Enter run"),"ConfirmAndExecute missed Enter run hint");
                var cycleOpts = Options("""{"TabBehavior":"Cycle"}""");
                var cycleEd = new LineEditor(h,options:cycleOpts); Type(cycleEd,"go"); cycleEd.Apply(Pending(cycleEd,"gone","going"));
                Press(cycleEd,Down); string cycleHeader = TextWidth.WithoutSgr(new TerminalRenderer(cycleOpts,h).BuildMenuLines(cycleEd.Menu,false,100,30,6,cycleEd.FilterText,false)[0]);
                Check(cycleHeader.Contains("Tab next · Enter confirm"),"TabBehavior.Cycle missed Tab next hint: " + cycleHeader);
                var cycleRunOpts = Options("""{"TabBehavior":"Cycle","EnterBehaviorWhenSelected":"ConfirmAndExecute"}""");
                var cycleRunEd = new LineEditor(h,options:cycleRunOpts); Type(cycleRunEd,"go"); cycleRunEd.Apply(Pending(cycleRunEd,"gone","going"));
                Press(cycleRunEd,Down); string cycleRunHeader = TextWidth.WithoutSgr(new TerminalRenderer(cycleRunOpts,h).BuildMenuLines(cycleRunEd.Menu,false,100,30,6,cycleRunEd.FilterText,false)[0]);
                Check(cycleRunHeader.Contains("Tab next · Enter run"),"TabBehavior.Cycle + ConfirmAndExecute missed Enter run hint: " + cycleRunHeader);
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
            Run("Hidden panel headers use no rows in either focus and leave navigation and tooltips intact", () =>
            {
                foreach (var layout in Enum.GetValues<LayoutMode>())
                {
                    var o = Options("""{"ShowPanelHeaders":false,"MaxRows":2,"MaxColumns":1}"""); o.LayoutMode=layout;
                    bool stacked=layout==LayoutMode.StackedSections;
                    var e=new LineEditor(h,options:o); Type(e,"go"); var pending=Pending(e);
                    e.Apply(pending with { Items=[new("gone","gone","detail",CompletionResultType.Command),new("going","going","",CompletionResultType.Command)] });
                    var renderer=new TerminalRenderer(o,h);
                    string[] Draw(int rows)=>renderer.BuildMenuLines(e.Menu,false,70,30,rows,e.FilterText,e.ShowSecondaryHistory)
                        .Select(s=>TextWidth.WithoutSgr(s).Trim()).ToArray();
                    Check(Draw(1).SequenceEqual(["gone"]),"one row should show the focused completion");
                    Check(Draw(2).SequenceEqual(stacked ? ["go recent","gone"] : new[]{"gone","going"}),"extra header or wrong row budget");
                    Press(e,Down); State(e,"gone",true); var lines=Draw(3);
                    Check(lines.Length==3 && lines[^1].Contains("detail"),"hidden header suppressed the tooltip");
                    Press(e,'R',true); State(e,"go");
                    Check(Draw(1).SequenceEqual(["go recent"]) && Draw(2).SequenceEqual(stacked ? ["go recent","gone"] : new[]{"go recent","go old"}),"wrong history-focus row budget");
                    Press(e,Down); Press(e,Down); State(e,"go old",true); Check(Draw(1).Single().Contains("go old"),"selected history scrolled out of view");
                    Type(e,"!"); Check(e.Menu.Mode==MenuMode.HistoryList && Draw(3).Length==0,"empty history drew a placeholder or left filtering mode");
                }
            });
            Run("Long history labels leave mixed grid columns to regular candidates, with useful suffixes", () =>
            {
                const string query = "git st";
                foreach (var glyph in new[]{GlyphMode.Unicode,GlyphMode.Ascii})
                {
                    var o = new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, GlyphMode=glyph, ShowHints=false, ShowTooltips=false };
                    var store = new HistoryStore(path,o); var specs = new SpecRegistry().Snapshot(o);
                    var fast = new FastCompletion(store,o,specs); var renderer = new TerminalRenderer(o,store);
                    var menu = new MenuState(); CompletionSnapshot Grid() => fast.Complete(new(query,query.Length,1),out _);
                    string Draw(int w) => TextWidth.WithoutSgr(string.Join('\n',renderer.BuildMenuLines(menu,false,w,30,10,query,true)));
                    menu.UpdateCompletions(Grid()); Draw(100); int wide = menu.GridColumns; Draw(60); int narrow = menu.GridColumns;
                    foreach (var flag in new[]{"--short","--branch","--ignored"}) store.Add("git status " + flag + " -- " + new string('x',45));
                    menu.UpdateCompletions(Grid());
                    foreach (var (w,cols) in new[]{(100,wide),(60,narrow)})
                    {
                        string frame = Draw(w);
                        Check(menu.GridColumns==cols && cols==(w==100 ? 6 : 5), $"long history took over {w}-column grid: {cols} -> {menu.GridColumns}");
                        Check(frame.Contains("status") && frame.Contains("stash") && new[]{"sh","br","ig"}.All(t=>frame.Contains("--"+t)), "missing differing history flags: "+frame);
                        Check(frame.Split('\n').All(s=>TextWidth.GetDisplayWidth(s)<=w) && (glyph!=GlyphMode.Ascii || frame.All(char.IsAscii)),"overflow or wrong truncation glyphs");
                    }
                    // The first differing UTF-16 unit is inside a skin-tone modifier, not a safe label boundary.
                    var unicode=new HistoryStore(path,o); foreach(string hand in new[]{"👍🏼","👍🏽"}) unicode.Add("git status " + hand + new string('x',40));
                    menu.UpdateCompletions(new FastCompletion(unicode,o,specs).Complete(new(query,query.Length,2),out _));
                    string compact = Draw(60);
                    Check(compact.Contains("👍🏼") && compact.Contains("👍🏽"),"left elision split the displayed grapheme");
                }
            });
            Run("Stacked history removes only passive duplicates, fills vacancies, and gives empty sections no rows", () =>
            {
                const string query="git st", other="echo git st older", line="git status --short --untracked-files=all";
                var o = new EditorOptions { LayoutMode=LayoutMode.StackedSections, HistoryMode=HistoryMode.MemoryOnly, HistoryDuplicates=HistoryDuplicates.None, ShowHints=false, ShowTooltips=false };
                var store = new HistoryStore(path,o); store.Add(other); for (int i=0;i<12;i++) store.Add(line);
                var e = new LineEditor(store,options:o,fast:new(store,o)); var renderer = new TerminalRenderer(o,store);
                string Draw(int rows=8) => TextWidth.WithoutSgr(string.Join('\n',renderer.BuildMenuLines(e.Menu,false,100,30,rows,e.FilterText,e.ShowSecondaryHistory)));
                Type(e,query); var native=Pending(e,"stage") with { ReplacementIndex=4,ReplacementLength=2 };
                string grid=Draw(); Check(grid.Contains("History (1)") && grid.Contains(other) && !grid[..grid.IndexOf("Completions",StringComparison.Ordinal)].Contains(line),"passive history did not backfill after repeated matches");
                Check(!Draw(2).Contains("History") && e.Menu.CurrentItemCount==1,"short panel spent the selectable row on passive history");
                Press(e,'R',true); string list=Draw(); Check(!list.Contains("Completions") && e.Menu.VisibleRows>3 && e.Menu.HistoryItems.Count==13,"empty passive grid reserved history rows or deduped active repeats");
                Press(e,Down); State(e,line,true); Check(e.Apply(native),"late native result rejected");
                list=Draw(); string passive=list[list.IndexOf("Completions",StringComparison.Ordinal)..];
                Check(passive.Contains("stage") && !passive.Contains("--short") && e.Menu.GridColumns==1 && e.Menu.GetSelectedHistory()==line,"late passive grid duplicated history or stole focus");
                Press(e,Esc); State(e,query); Draw(); Check(e.Menu.CurrentItemCount==2,"passive projection leaked into restored snapshot");
                Press(e,Down); State(e,line,true); Press(e,Tab); State(e,line);
            });
            Run("Passive dedup uses the complete case-sensitive edit, not the label or a cached query alone", () =>
            {
                const string q="tool ", lower="tool -d Demo", upper="tool -D Demo", other="echo tool elsewhere";
                var o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, LayoutMode=LayoutMode.StackedSections, HistoryCompletion=false, ShowHints=false, ShowTooltips=false };
                var store=new HistoryStore(path,o); foreach(string s in new[]{other,lower,upper}) store.Add(s);
                var e=new LineEditor(store,options:o); var renderer=new TerminalRenderer(o,store);
                string Draw()=>TextWidth.WithoutSgr(string.Join('\n',renderer.BuildMenuLines(e.Menu,e.AwaitingCompletion,100,30,12,e.FilterText,e.ShowSecondaryHistory)));
                Type(e,q); var native=Pending(e); string before=Draw();
                Check(before.Contains("History (3)") && before.Contains(lower) && before.Contains(upper),"disabled history grid lost independent passive history or wrong 3+ count");
                // Both labels are history strings. Only the first replaces the WHOLE draft.
                Check(e.Apply(native with { Items=[new(lower,lower,"",CompletionResultType.History,new(0,q.Length)),
                    new(upper,upper,"",CompletionResultType.History,new(q.Length,0))] }),"native history selection fixture rejected");
                string after=Draw(); string top=after[..after.IndexOf("Completions",StringComparison.Ordinal)];
                Check(top.Contains("History (2)") && top.Contains(upper) && !top.Contains(lower),"stale exclusion set, case folding, or excluded a token edit");
                Press(e,'R',true); string list=Draw(); string bottom=list[list.IndexOf("Completions",StringComparison.Ordinal)..];
                Check(bottom.Contains(upper) && !bottom.Contains(lower),"non-equivalent provider edit removed from passive grid");
                // The Ctrl+R list is capped; an older fast entry outside it still belongs in the passive grid.
                o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, HistoryDuplicates=HistoryDuplicates.None, LayoutMode=LayoutMode.StackedSections, NativeCompletion=false, ShowHints=false };
                store=new HistoryStore(path,o); store.Add(lower); for(int i=0;i<81;i++) store.Add(upper);
                e=new LineEditor(store,options:o,fast:new(store,o)); renderer=new TerminalRenderer(o,store); Type(e,q); e.FlushRequest(_=>throw new Exception());
                Press(e,'R',true); list=Draw(); bottom=list[list.IndexOf("Completions",StringComparison.Ordinal)..];
                Check(e.Menu.HistoryItems.Count==80 && bottom.Contains(lower) && !bottom.Contains(upper),"blanket-filtered older distinct history or altered the active list");
            });
            Run("Pure history gets wide cells; reflow on native arrival preserves the selected full edit and Esc", () =>
            {
                foreach (bool live in new[]{true,false})
                {
                    const string query="tool "; var o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, LiveInsertOnNavigate=live, ShowHints=false, ShowTooltips=false };
                    var store=new HistoryStore(path,o); string oldest="tool 界面\n"+new string('z',45); store.Add(oldest);
                    for(int i=1;i<6;i++) store.Add($"tool 界面{i} "+new string('x',45));
                    var e=new LineEditor(store,options:o,fast:new(store,o)); var renderer=new TerminalRenderer(o,store);
                    void Draw()=>renderer.BuildMenuLines(e.Menu,false,100,30,2,e.FilterText,e.ShowSecondaryHistory);
                    Type(e,query); var native=Pending(e,"other"); Draw(); Check(e.Menu.GridColumns==2,"all-history grid lost wide cells");
                    Press(e,Tab,shift:true); Draw(); var picked=e.Menu.GetSelectedCompletion(); Check(picked?.CompletionText==oldest && e.Menu.ScrollTopRow==2,"history scrolling lost oldest entry");
                    Check(e.Apply(native),"native rejected"); Draw(); State(e,live?oldest:query,true);
                    Check(e.Menu.GridColumns==6 && e.Menu.ScrollTopRow==0 && ReferenceEquals(picked,e.Menu.GetSelectedCompletion()),"column change moved selection");
                    Press(e,Esc); State(e,query); Press(e,Tab,shift:true); Press(e,Left); Press(e,Tab); State(e,oldest);
                }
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
            Run("PSReadLine history inheritance: multiline backticks, SkipCommands, ordering, and read-only safety", () =>
            {
                string psrl = Path.GetTempFileName();
                string jsonl = Path.GetTempFileName();
                try
                {
                    File.WriteAllLines(psrl, ["echo legacy", "skip secret-psrl", "Write-Output first`", "Write-Output second", "git status --short"]);
                    File.WriteAllLines(jsonl, [JsonSerializer.Serialize("git log --oneline")]);
                    var psrlBytes = File.ReadAllBytes(psrl);
                    var jsonlBytes = File.ReadAllBytes(jsonl);

                    var opts = Options("""{"SkipCommands":["^skip\\s"],"InheritPSReadLineHistory":true}""");
                    var store = new HistoryStore(jsonl, opts, psrl);
                    Check(store.RecallNewestFirst().SequenceEqual(["git log --oneline", "git status --short", "Write-Output first\nWrite-Output second", "echo legacy"]),
                        "PSReadLine inheritance order/multiline/filter failed: " + string.Join(" | ", store.RecallNewestFirst()));
                    Check(File.ReadAllBytes(psrl).SequenceEqual(psrlBytes) && File.ReadAllBytes(jsonl).SequenceEqual(jsonlBytes),
                        "Loading inherited PSReadLine history modified a file on disk");

                    store.SetPolicy(Options("""{"SkipCommands":["^skip\\s"],"InheritPSReadLineHistory":false}"""));
                    Check(store.RecallNewestFirst().SequenceEqual(["git log --oneline"]), "Disabling InheritPSReadLineHistory did not drop inherited entries");

                    store.SetPolicy(Options("""{"HistoryMode":"MemoryOnly","InheritPSReadLineHistory":true}"""));
                    Check(store.RecallNewestFirst().Count == 0, "MemoryOnly mode loaded PSReadLine history from disk");
                }
                finally { File.Delete(psrl); File.Delete(jsonl); }
            });
            Run("InlinePrediction: ghost suffix, full/word accept, mid-line safety, Esc suppress and None mode", () =>
            {
                var o = new EditorOptions { HistoryMode = HistoryMode.MemoryOnly };
                var store = new HistoryStore(path, o);
                store.Add("cd C:\\Users\\FGJ\\Projects");
                store.Add("git status --short --branch");
                store.Add("git status\ngit diff"); // Multiline entry must be skipped by inline prediction.

                var e = new LineEditor(store, options: o);
                Type(e, "git st");
                Check(e.InlineSuggestion == "atus --short --branch", "wrong inline suggestion: " + e.InlineSuggestion);

                // Arrow selection hides ghost text; Esc restores it.
                e.Apply(Pending(e, "status", "stash") with { ReplacementIndex = 4, ReplacementLength = 2 });
                Press(e, Down); Check(e.InlineSuggestion is null, "ghost remained visible during grid preview");
                Press(e, Esc); Check(e.InlineSuggestion == "atus --short --branch", "ghost did not return after UndoPreview");
                Press(e, Esc); Check(e.InlineSuggestion is null, "Esc dismiss did not suppress inline suggestion");
                Type(e, "a"); Check(e.InlineSuggestion == "tus --short --branch", "editing did not re-enable inline suggestion");

                // Right accepts full suggestion; Ctrl+Z undoes cleanly.
                Press(e, Right); State(e, "git status --short --branch");
                Check(e.InlineSuggestion is null, "exact match still showed ghost text");
                Press(e, 'Z', true); State(e, "git sta");

                // End also accepts full suggestion at EOL; mid-line End moves normally without accepting.
                Press(e, Left); Check(e.InlineSuggestion is null, "mid-line cursor showed inline suggestion");
                Press(e, 35); State(e, "git sta"); // Moved to end without inserting ghost.
                Press(e, 35); State(e, "git status --short --branch"); // At EOL, End accepts full ghost.

                // Ctrl+Right and Alt+F accept word-by-word including path segments.
                var w = new LineEditor(store, options: o);
                Type(w, "git st");
                Press(w, Right, ctrl: true); State(w, "git status");
                w.HandleKey(Key('F', 'f', alt: true), out _); State(w, "git status --short");
                Press(w, Right, ctrl: true); State(w, "git status --short --branch");

                var p = new LineEditor(store, options: o);
                Type(p, "cd C:\\U");
                Press(p, Right, ctrl: true); State(p, "cd C:\\Users");
                Press(p, Right, ctrl: true); State(p, "cd C:\\Users\\FGJ");
                Press(p, Right, ctrl: true); State(p, "cd C:\\Users\\FGJ\\Projects");

                // None disables inline prediction completely.
                var off = new LineEditor(store, options: new EditorOptions { HistoryMode = HistoryMode.MemoryOnly, InlinePrediction = InlinePrediction.None });
                Type(off, "git st");
                Check(off.InlineSuggestion is null, "InlinePrediction.None still produced suggestion");
                Press(off, Right); State(off, "git st");
            });
            return passed.ToArray();
        }
        finally { File.Delete(path); }
    }
}
