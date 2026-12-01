using System.Diagnostics;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Language;
using static PSAutocomplete.Tests.Phase1A;

namespace PSAutocomplete.Tests;

public static class Phase3
{
    private sealed class Timing(string target) : ICompletionObserver
    {
        private readonly object _lock = new();
        private long _revision = -1, _start;
        private double _compute = -1, _visible = -1, _native = -1;
        public void Edited(long rev, string text, int cursor)
        {
            if (text != target || cursor != text.Length) return;
            lock (_lock) { _revision = rev; _start = Stopwatch.GetTimestamp(); _compute = _visible = _native = -1; }
        }
        public void Computed(long rev, double ms) { lock (_lock) { if (rev == _revision) _compute = ms; } }
        public void Visible(long rev) { lock (_lock) { if (rev == _revision && _visible < 0) _visible = Stopwatch.GetElapsedTime(_start).TotalMilliseconds; } }
        public void NativeReady(long rev) { lock (_lock) { if (rev == _revision) _native = Stopwatch.GetElapsedTime(_start).TotalMilliseconds; } }
        public string Sample()
        {
            lock (_lock)
            {
                Check(_compute >= 0 && _visible >= 0 && _native >= 0, "Missing same-revision timing stage");
                return string.Create(CultureInfo.InvariantCulture, $"{_compute:F3},{_visible:F3},{_native:F3}");
            }
        }
    }
    public static string TimedPrompt(string path)
    {
        var h = new HistoryStore(path); h.Add("git status --short"); var timing = new Timing("git sta");
        string line = Reader.ReadInteractiveLine(h, observer:timing);
        Check(line == "git status", "Late native result changed the selected fast item");
        return timing.Sample();
    }

    // Observe the final selectable grid after a real current-runspace native result, without a terminal.
    public static string[] GridLabels(string line, bool enableSpecs = true)
    {
        var o = new EditorOptions { HistoryMode = HistoryMode.Disabled, SpecCompletion = enableSpecs };
        var h = new HistoryStore(options: o);
        var editor = new LineEditor(h, options: o, fast: new(h, o, new SpecRegistry().Snapshot(o)));
        Type(editor, line);
        Check(editor.AwaitingCompletion, "Probe requires nonempty input");
        using var engine = new CompletionEngine();
        editor.FlushRequest(engine.Request);
        engine.RunHostLoop(s => { Check(editor.Apply(s), "Probe discarded current native result"); engine.SignalShutdown(); });
        return editor.Menu.Completions?.Items.Select(i => i.ListItemText).ToArray() ?? [];
    }

    public static string[] Replay()
    {
        string path = Path.GetTempFileName();
        try
        {
            var h = new HistoryStore(path); h.Add("git status"); h.Add("git stash");
            var o = new EditorOptions(); var fast = new FastCompletion(h,o);
            var results = new List<string>(); void Run(string name, Action t) { t(); results.Add(name); }
            Run("Fast preview stays selected through native merge; per-item ranges, exact Esc", () =>
            {
                var e = new LineEditor(h,options:o,fast:fast); Type(e,"git st");
                var q = Pending(e,"status","stage") with { ReplacementIndex=4, ReplacementLength=2 };
                Check(e.AwaitingCompletion && e.Menu.CurrentItemCount == 2, "fast tier not immediately selectable");
                Press(e,Down); State(e,"git stash",true); Check(e.Apply(q),"native rejected"); State(e,"git stash",true);
                Check(e.Menu.CurrentItemCount == 3 && !e.AwaitingCompletion, "duplicate edit or failed native merge");
                Press(e,Right); State(e,"git status",true); Press(e,Right); State(e,"git stage",true);
                Press(e,Esc); State(e,"git st"); Press(e,Down); Type(e,"!"); State(e,"git stash!");
            });
            Run("Taken-over fast edits reject old native; empty/invalid native preserves usable fast grid", () =>
            {
                var e = new LineEditor(h,fast:fast); Type(e,"git st"); var q = Pending(e,"old"); Press(e,Down); Press(e,Enter); State(e,"git stash");
                Type(e,"!"); Check(!e.Apply(q),"native clobbered confirmed edit");
                var x = new LineEditor(h,fast:fast); Type(x,"git st"); Press(x,Down); q = Pending(x,"bad") with { ReplacementIndex=-1 };
                State(x,"git stash",true); x.Apply(q); State(x,"git stash",true); Press(x,Esc); State(x,"git st");
                Press(x,'R',true); Press(x,Down); State(x,"git stash",true); Press(x,Esc); State(x,"git st");
            });
            Run("Fast-only, native-only and no sources; history never overwrites text after caret", () =>
            {
                var only = new EditorOptions { NativeCompletion=false }; var e = new LineEditor(h,options:only,fast:new(h,only));
                Type(e,"git st"); e.FlushRequest(_=>throw new Exception("native ran")); State(e,"git st"); Check(!e.AwaitingCompletion && e.Menu.CurrentItemCount==2,"fast-only stuck busy");
                Press(e,Left); e.FlushRequest(_=>throw new Exception("native ran")); Check(e.Menu.Mode==MenuMode.Hidden,"whole history entry offered in mid-line");
                var none = new EditorOptions { NativeCompletion=false, HistoryCompletion=false }; e=new(h,options:none,fast:new(h,none));
                Type(e,"git st"); e.FlushRequest(_=>throw new Exception("native ran")); Check(e.Menu.Mode==MenuMode.Hidden && !e.AwaitingCompletion,"all-off pending");
                var native = new EditorOptions {HistoryCompletion=false}; e=new(h,options:native,fast:new(h,native)); Type(e,"git st"); var q=Pending(e,"native");
                Check(e.Menu.Mode==MenuMode.Hidden && e.Apply(q) && e.Menu.CurrentItemCount==1,"native-only failed");
            });
            Run("Styled provider labels and tips do not leak markup into grid; exact insertion preserved", () =>
            {
                var item = CompletionItem.FromNative(new CompletionResult("status ", "\x1b[34mstatus\x1b[0m", CompletionResultType.ParameterValue, "\u009b1mHelp\u009b0m"));
                Check(item.ListItemText=="status" && item.ToolTip=="Help" && item.Insertion(true)==("status ",7),"bridge display cleanup changed the edit");
            });
            var registry = new SpecRegistry(); var catalog = registry.Snapshot(o);
            CompletionSnapshot Predict(string line, int? cursor = null) => new FastCompletion(h, new EditorOptions { HistoryCompletion=false }, catalog)
                .Complete(new(line,cursor ?? line.Length,1),out _);
            Run("CLI specs: native AST context, middle-token edit, nested commands, attached values", () =>
            {
                string s = "'😀'; git stXYZ --tail"; int middle = s.IndexOf("XYZ",StringComparison.Ordinal);
                var list = Predict(s,middle); var status=list.Items.Single(i=>i.CompletionText=="status");
                var range=list.RangeOf(status); Check(s.Remove(range.Start,range.Length).Insert(range.Start,status.CompletionText)=="'😀'; git status --tail", "wrong UTF-16 word range");
                foreach (string x in new[]{"x | agy mcp li", "x\nagy.exe mcp li", "& 'C:\\tools\\agy.exe' mcp li"})
                    Check(Predict(x).Items.Single().CompletionText=="list", "wrong command tree: " + x);
                Check(Predict("git -C 'some folder' st").Items.Any(i=>i.CompletionText=="status"), "path option consumed the subcommand");
                Check(Predict("git -").Items.Any(i=>i.CompletionText=="-C") && Predict("git -").Items.Any(i=>i.CompletionText=="-c"), "case-distinct CLI options collapsed");
                s="git status --untracked-files=alXXX other"; list=Predict(s,s.IndexOf("XXX",StringComparison.Ordinal));
                var all=list.Items.Single(); range=list.RangeOf(all); Check(s.Remove(range.Start,range.Length).Insert(range.Start,all.CompletionText)=="git status --untracked-files=all other","attached value damaged key/suffix");
                Check(Predict("agy --effort xh").Items.Single().CompletionText=="xhigh", "option argument scope");
                foreach (string x in new[]{"git st # note","git --% st","git --unknown st","git -- st","git st; ","git st > file", "Write-Output 'git st'", "git $unknown st"})
                    Check(Predict(x).Items.Count==0,"claimed dynamic or unrelated context: "+x);
            });
            Run("Native adapter argv preserves literal data and the partial word without evaluating syntax", () =>
            {
                static CommandAst Command(string text) => (CommandAst)Parser.ParseInput(text,out _,out _).FindAll(a=>a is CommandAst,true).Last();
                const string text="'before'; docker ps --format '{{.Names}}' --key='two words' after";
                int caret=text.IndexOf("words",StringComparison.Ordinal)+2;
                Check(NativeAdapterSession.TryLiteralInput(Command(text),caret,out var line,out var pos,out var argv) &&
                    line==text[10..] && pos==caret-10 && argv.SequenceEqual(new[]{"ps","--format","{{.Names}}","--key=two wo"}),"lost composite cursor/attached quoted prefix");
                const string args="tool 'team''s (a|b)' pkg@1.0 jsonpath='{.items}' '#123'  ";
                Check(NativeAdapterSession.TryLiteralInput(Command(args),args.Length,out line,out pos,out argv) && line==args &&
                    argv.SequenceEqual(new[]{"team's (a|b)","pkg@1.0","jsonpath={.items}","#123",""}),"changed literal words or trailing empty argument");
                const string later="rg --co $variable";
                Check(!NativeAdapterSession.TryLiteralInput(Command(later),7,out _,out _,out _),"ignored expression after caret");
                foreach(string invalid in new[]{"rg $variable --co","rg @words --co","rg \"a`t\" --co","rg --% --co","rg <# note #> --co","rg #123 --co","rg --co > output"})
                    Check(!NativeAdapterSession.TryLiteralInput(Command(invalid),invalid.Length,out _,out _,out _),"claimed non-literal command: "+invalid);
            });
            Run("Spec path policy follows the literal slot, including no-match enums and explicit paths", () =>
            {
                var f = new FastCompletion(h, o, catalog);
                NativePathHint? Hint(string line) { f.Complete(new(line, line.Length, 1), out var hint); return hint; }
                foreach (string line in new[]{"git status ","git status --short ","agy --effort Host","git status --porcelain=missing"})
                    Check(Hint(line) == NativePathHint.Suppress, "Expected provider filter: " + line);
                foreach (string line in new[]{"git add ","git status sr","git status .\\","git status -- ","git status src ","git status '","agy --add-dir "})
                    Check(Hint(line) is NativePathHint.Lookup, "Expected path lookup: " + line);
                foreach (string line in new[]{"cd E:","git status --unknown ","agy --model ","unknown-tool "})
                    Check(Hint(line) is null, "Changed native-only slot: " + line);
            });
            Run("Atomic spec overrides, safe quoted choices and current-provider path hints", () =>
            {
                const string raw="""{"version":1,"name":"teamctl","options":[{"name":"--choice","choices":["a'b $(x)"]},{"name":"--config=","value":"path"},{"name":"--target","value":"native"}]}""";
                registry.Register(raw,false); bool rejected=false;
                try { registry.Register(raw.Replace("\"path\"","\"script\""),true); } catch(ArgumentException){ rejected=true; }
                Check(rejected,"accepted arbitrary provider"); catalog=registry.Snapshot(o);
                var q=Predict("teamctl --choice 'a"); var val=q.Items.Single();
                Check(val.CompletionText=="'a''b $(x)'" && q.RangeOf(val)==new EditRange(17,2),"choice not quoted as literal");
                var f=new FastCompletion(h,o,catalog); const string line="teamctl --config=.\\sr";
                f.Complete(new(line,line.Length,1),out var hint);
                Check(hint==new NativePathHint.Lookup(".\\sr",new(17,4)),"attached path provider range");
                f.Complete(new("teamctl --target d",18,2),out hint); Check(hint==null,"dynamic value mistaken for a file");
                registry.Remove("teamctl"); Check(!registry.Snapshot(o).ContainsKey("teamctl") && catalog.ContainsKey("teamctl"),"changed an in-flight catalog");
            });
            Run("Native arriving during history preview or highlight-only selection preserves focus", () =>
            {
                var highlight = new EditorOptions { LiveInsertOnNavigate=false }; var e=new LineEditor(h,options:highlight,fast:new(h,highlight,catalog));
                Type(e,"git st"); var native=Pending(e,"status","stage") with { ReplacementIndex=4,ReplacementLength=2 }; Press(e,Down); State(e,"git st",true);
                e.Apply(native); State(e,"git st",true); Press(e,Enter); State(e,"git status");
                e=new(h,options:o,fast:new(h,o,catalog)); Type(e,"git st"); native=Pending(e,"stage"); Press(e,'R',true); Press(e,Down); State(e,"git stash",true);
                Check(e.Apply(native) && e.Menu.Mode==MenuMode.HistoryList,"native stole focus"); State(e,"git stash",true); Press(e,Esc); State(e,"git st");
                Check(e.Menu.Completions!.Items.Any(i=>i.CompletionText=="stage"),"did not cache native in history");
            });
            return results.ToArray();
        }
        finally { File.Delete(path); }
    }
}
