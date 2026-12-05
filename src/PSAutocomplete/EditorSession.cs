using System.Management.Automation;
using System.Management.Automation.Language;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PSAutocomplete;

// One instance per module session, not per process. Configuration is a validated snapshot per prompt.
public sealed class EditorSession
{
    public EditorSession() { }
    public EditorSession(string directory, EngineIntrinsics host)
    {
        // Neither entry point may be a module-bound closure: even an unbound fallback
        // inherits the wrong command scope if ReadLine entered from the module's scope.
        ReaderHook = CallerHook("[Diagnostics.DebuggerHidden()] param() $owner.ReadLine()", this);
        Adapters = new(directory, host);
    }
    public ScriptBlock? ReaderHook { get; }

    // Bind just the receiver as an object constant in a fixed template, NOT its session
    // state. No global callback table, module lookup, private PS reflection or user text.
    internal static ScriptBlock CallerHook(string template, object owner)
    {
        var tree = Parser.ParseInput(template, out _, out _);
        var call = (InvokeMemberExpressionAst)((CommandExpressionAst)((PipelineAst)tree.EndBlock.Statements[0]).PipelineElements[0]).Expression;
        var bound = new InvokeMemberExpressionAst(call.Extent, new ConstantExpressionAst(call.Expression.Extent, owner),
            (CommandElementAst)call.Member.Copy(), call.Arguments?.Select(a => (ExpressionAst)a.Copy()), false);
        var statement = new PipelineAst(call.Extent, new CommandExpressionAst(call.Extent, bound, null));
        return new ScriptBlockAst(tree.Extent, (ParamBlockAst)tree.ParamBlock.Copy(), new StatementBlockAst(call.Extent, [statement], null), false).GetScriptBlock();
    }
    public EditorSession(string directory, EngineIntrinsics host, ScriptBlock fallback) => Adapters = new(directory, host, fallback);
    public NativeAdapterSession? Adapters { get; }
    private bool _readerEnabled;
    public void SetReaderEnabled(bool enabled)
    {
        Adapters?.SetEnabled(enabled && _options.AutoLoadNativeCompleters && _options.NativeCompletion);
        _readerEnabled = enabled;
    }
    private EditorOptions _options = new();
    private HistoryStore? _history;
    private readonly SpecRegistry _specs = new();
    public void RegisterSpec(string json, bool force) => _specs.Register(json, force);
    public void UnregisterSpec(string name) => _specs.Remove(name);
    public SpecInfo[] GetSpecs() => _specs.List(_options);
    public string Configuration => JsonSerializer.Serialize(_options, EditorOptions.Json);

    public void Configure(string json)
    {
        var patch = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false }) as JsonObject
                    ?? throw new ArgumentException("Options must be an object.");
        var merged = JsonNode.Parse(Configuration)!.AsObject();
        var defaults = JsonSerializer.SerializeToNode(new EditorOptions(), EditorOptions.Json)!.AsObject();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in patch)
        {
            string name = defaults.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Key
                          ?? throw new ArgumentException($"Unknown option: {key}");
            if (!keys.Add(name)) throw new ArgumentException($"Duplicate option: {key}");
            merged[name] = (value ?? defaults[name])?.DeepClone(); // null resets this field.
        }
        var next = merged.Deserialize<EditorOptions>(EditorOptions.Json)!;
        next.Validate();
        Apply(next);
    }
    public void Reset() => Apply(new());
    private void Apply(EditorOptions next)
    {
        Adapters?.SetEnabled(_readerEnabled && next.AutoLoadNativeCompleters && next.NativeCompletion);
        if (!string.Equals(_options.HistoryPath, next.HistoryPath, StringComparison.OrdinalIgnoreCase)) _history = null;
        else _history?.SetPolicy(next);
        _options = next;
    }
    public string ReadLine()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) return Console.ReadLine() ?? "";
        return Reader.ReadInteractiveLine(_history ??= new HistoryStore(_options.HistoryPath, _options),
            _options.InputMode == InputMode.VT, options: _options, specs: _specs.Snapshot(_options), adapters: Adapters);
    }
    internal EditorOptions Options => _options;
}

internal enum InputMode { Win32, VT }
internal enum LayoutMode { SinglePaneSwitch, StackedSections }
internal enum Theme { CatppuccinMocha, Terminal16, TokyoNight }
internal enum GlyphMode { Unicode, Ascii, NerdFont }
internal enum EnterBehavior { Confirm, ConfirmAndExecute, ExecuteHistoryOnly }
internal enum TabBehavior { Confirm, Cycle }
internal enum InlinePrediction { None, History }
internal enum HistoryMode { File, MemoryOnly, Disabled }
internal enum HistoryMatch { PrefixAndSubstring, Prefix, Fuzzy }
internal enum HistoryDuplicates { Consecutive, All, None }

internal sealed class EditorOptions
{
    internal static readonly JsonSerializerOptions Json = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    public bool SpecCompletion { get; set; } = true;
    public string[] BuiltInSpecs { get; set; } = ["git", "agy"];
    public bool HistoryCompletion { get; set; } = true;
    public bool NativeCompletion { get; set; } = true;
    public bool AutoLoadNativeCompleters { get; set; }
    public InputMode InputMode { get; set; }
    public EnterBehavior EnterBehaviorWhenSelected { get; set; }
    public TabBehavior TabBehavior { get; set; }
    public bool SmartMultilineEnter { get; set; } = true;
    public InlinePrediction InlinePrediction { get; set; } = InlinePrediction.History;
    public bool AutoAppendSpace { get; set; }
    public bool LiveInsertOnNavigate { get; set; } = true;
    public bool AutoAppendDirectorySeparator { get; set; } = true;
    public Dictionary<string, string> KeyMap { get; set; } = [];
    public LayoutMode LayoutMode { get; set; }
    public int MaxRows { get; set; } = 8;
    public int MaxColumns { get; set; } = 6;
    public int MaxColumnWidth { get; set; } = 36;
    public bool ShowPanelHeaders { get; set; } = true;
    public bool ShowHints { get; set; } = true;
    public bool ShowTooltips { get; set; } = true;
    public Theme Theme { get; set; }
    public GlyphMode GlyphMode { get; set; }
    public Dictionary<string, string> Colors { get; set; } = [];
    public HistoryMode HistoryMode { get; set; }
    public string HistoryPath { get; set; } = HistoryStore.GetDefaultHistoryPath();
    public bool InheritPSReadLineHistory { get; set; } = true;
    public int MaxHistory { get; set; } = 5000;
    public HistoryMatch HistoryMatch { get; set; }
    public HistoryDuplicates HistoryDuplicates { get; set; }
    public string[] SkipCommands { get; set; } = [];
    public string[] MemoryOnlyCommands { get; set; } = [];
    internal KeyBindings Bindings { get; private set; } = KeyBindings.Empty;
    internal Palette Palette { get; private set; } = Palette.Default;
    internal HistoryRules Rules { get; private set; } = HistoryRules.Default;
    internal void Validate()
    {
        if (!Enum.IsDefined(InputMode) || !Enum.IsDefined(Theme) || !Enum.IsDefined(LayoutMode) || !Enum.IsDefined(GlyphMode) ||
            !Enum.IsDefined(EnterBehaviorWhenSelected) || !Enum.IsDefined(TabBehavior) || !Enum.IsDefined(InlinePrediction) ||
            !Enum.IsDefined(HistoryMode) || !Enum.IsDefined(HistoryMatch) || !Enum.IsDefined(HistoryDuplicates))
            throw new ArgumentException("Invalid enumerated option value.");
        if (MaxRows is < 1 or > 40 || MaxColumns is < 1 or > 16 || MaxColumnWidth is < 8 or > 120 || MaxHistory is < 1 or > 100000)
            throw new ArgumentOutOfRangeException("Expected MaxRows 1..40, MaxColumns 1..16, MaxColumnWidth 8..120 and MaxHistory 1..100000.");
        if (BuiltInSpecs.Any(s => s == null || !SpecRegistry.BuiltIns.ContainsKey(s)) || BuiltInSpecs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != BuiltInSpecs.Length)
            throw new ArgumentException("BuiltInSpecs must contain distinct built-in command names (git, agy).");
        if (!Path.IsPathFullyQualified(HistoryPath) || !string.Equals(Path.GetExtension(HistoryPath), ".jsonl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("HistoryPath must be an absolute path to a dedicated .jsonl file.");
        HistoryPath = Path.GetFullPath(HistoryPath);
        Bindings = new KeyBindings(KeyMap);
        Palette = new Palette(Theme, Colors);
        Rules = new HistoryRules(SkipCommands, MemoryOnlyCommands);
    }
}
