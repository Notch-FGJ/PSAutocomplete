using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PSAutocomplete;

public sealed record NativeAdapterInfo(string Name, string Kind, string Generator, string State, string? Executable, string Source);

// One owner and one on-demand, profile-free pwsh process per module instance. The child retains
// generated script blocks and helpers. Only completion data comes back to the interactive runspace.
public sealed class NativeAdapterSession : IDisposable
{
    private sealed record Entry(string Name, string Kind, string[]? Arguments, string Source);
    private sealed record Attempt(string? Path, string State, long Epoch);
    private readonly string _directory;
    private readonly Lazy<Dictionary<string, Entry>> _entries;
    private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private IDisposable? _child;
    private Process? _process;
    private CancellationTokenSource? _invoking;
    private Runspace? _worker;
    private readonly EngineIntrinsics _host;
    private readonly ScriptBlock _fallback;
    private bool _installed;
    private long _epoch;
    private bool _initialized;
    private byte[]? _environment;
    private CompletionEngine? _query;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    internal NativeAdapterSession(string directory, EngineIntrinsics host, ScriptBlock? fallback = null)
    {
        _directory = directory; _host = host;
        _fallback = fallback ?? EditorSession.CallerHook("param($word,$ast,$cursor) $owner.Complete($word,$ast,$cursor,$ExecutionContext)", this);
        _entries = new(() => JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(Path.Combine(directory, "NativeAdapters.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase));
    }

    // PowerShell 7.6 has no public Get-ArgumentCompleter. Inspect the single slot only on
    // lifecycle transitions; write/remove via the public cmdlet. On an unknown engine fail closed.
    private static ScriptBlock? ExistingFallback(EngineIntrinsics host)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var context = typeof(EngineIntrinsics).GetField("_context", instance)?.GetValue(host);
        var table = context?.GetType().GetProperty("NativeArgumentCompleters", instance);
        var key = typeof(EngineIntrinsics).Assembly.GetType("System.Management.Automation.RegisterArgumentCompleterCommand")?.GetField("FallbackCompleterKey", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as string;
        if (table?.PropertyType != typeof(Dictionary<string, ScriptBlock>) || key == null)
            throw new NotSupportedException("Cannot check ownership of this PowerShell version's native fallback; no adapter was installed.");
        return table.GetValue(context) is Dictionary<string, ScriptBlock> d && d.TryGetValue(key, out var block) ? block : null;
    }

    internal void SetEnabled(bool enabled)
    {
        if (enabled == _installed) return;
        var existing = ExistingFallback(_host);
        if (enabled && existing != null)
            throw new InvalidOperationException("Another PowerShell native fallback is registered; it was left unchanged.");
        if (enabled || ReferenceEquals(existing, _fallback))
            ScriptBlock.Create(@"param($b) Microsoft.PowerShell.Core\Register-ArgumentCompleter -NativeFallback -ScriptBlock $b -ErrorAction Stop").Invoke(new object?[]{enabled ? _fallback : null});
        _installed = enabled;
        if (!enabled) ClearCache();
    }

    internal bool SuppressFileFallback { get; private set; }
    internal void BeginCompletion(CompletionEngine engine) { _query = engine; SuppressFileFallback = false; }
    internal void EndCompletion() => _query = null;
    private Attempt Seen(string? path, string state) => new(path, state, Interlocked.Read(ref _epoch));

    public NativeAdapterInfo[] List() => _entries.Value.Values.Select(e => {
        _attempts.TryGetValue(e.Name, out var a);
        string state = a?.State ?? "NotLoaded";
        if (a?.Epoch != Interlocked.Read(ref _epoch) && state is "Loaded" or "QueryFailed") state = "NotLoaded";
        return new NativeAdapterInfo(e.Name, e.Kind, string.Join(' ', e.Arguments ?? []), state, a?.Path, e.Source);
    }).ToArray();

    // The fallback can also be consulted for missing commands and functions. Match a literal
    // bare catalog name first, then resolve normal host precedence. Never try './uv', an alias,
    // a .cmd/.ps1, or an arbitrary executable from the text being edited.
    public CompletionResult[] Complete(string word, CommandAst ast, int cursor, EngineIntrinsics host)
    {
        if (ast?.GetCommandName() is not { } token || token.Length == 0 || token.IndexOfAny(['/', '\\', ':']) >= 0) return [];
        var name = token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? token[..^4] : token;
        if (!_entries.Value.TryGetValue(name, out var entry) || host.SessionState.LanguageMode != PSLanguageMode.FullLanguage) return [];
        if (!TryLiteralInput(ast, cursor, out var line, out var position, out var words)) return [];
        var cwd = host.SessionState.Path.CurrentLocation;
        if (cwd.Provider.Name != "FileSystem") return [];
        RefreshEnvironment();
        if (_attempts.TryGetValue(name, out var failed) && failed.State is "Missing" or "Failed" or "TimedOut") return [];
        var resolved = host.InvokeCommand.GetCommand(token, CommandTypes.All);
        if (resolved == null) { _attempts[name] = Seen(null, "Missing"); return []; }
        if (resolved is not ApplicationInfo app) return [];
        string path = app.Path;
        if (!Path.IsPathFullyQualified(path) || !Path.GetFileName(path).Equals(name + ".exe", StringComparison.OrdinalIgnoreCase)) return [];
        try
        {
            var reply = Invoke(entry, path, cwd.ProviderPath, line, position, word ?? "", words);
            if (reply == null || reply.Properties["Error"]?.Value?.ToString() != "") {
                _attempts[name] = Seen(path, reply?.Properties["Error"]?.Value?.ToString() == "query" ? "QueryFailed" : "Failed");
                return [];
            }
            var items = new List<CompletionResult>();
            if (Unwrap(reply.Properties["Items"]?.Value) is IEnumerable rows)
                foreach (var row in rows)
                {
                    if (Unwrap(row) is not IList fields || fields.Count != 4) continue;
                    string? insert = fields[0]?.ToString(), label = fields[1]?.ToString(), tip = fields[3]?.ToString();
                    if (string.IsNullOrEmpty(insert) || insert.Any(char.IsControl) || string.IsNullOrEmpty(label) ||
                        !Enum.TryParse<CompletionResultType>(fields[2]?.ToString(), out var type)) continue;
                    items.Add(new(insert, label, type, string.IsNullOrWhiteSpace(tip) ? label : tip));
                }
            SuppressFileFallback = items.Count == 0 && reply.Properties["NoFiles"]?.Value is true;
            _attempts[name] = Seen(path, "Loaded");
            return items.ToArray();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Cancellation is transient; a genuine timeout/broken generator is retried only
            // after an explicit reset. Never surface an exception into PowerShell's input loop.
            if (e is not OperationCanceledException) _attempts[name] = Seen(path, e is TimeoutException ? "TimedOut" : "Failed");
            return [];
        }
    }
    private static object? Unwrap(object? value) => value is PSObject ps ? ps.BaseObject : value;

    // Local processes inherit environment at launch. A cluster/profile/PATH switch must not
    // query the previous context. Retain only a digest; never log or serialize host env values.
    private void RefreshEnvironment()
    {
        var vars = Environment.GetEnvironmentVariables();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var key in vars.Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase))
            hash.AppendData(Encoding.Unicode.GetBytes(key + "\0" + vars[key] + "\0"));
        var digest = hash.GetHashAndReset();
        if (_environment != null && !_environment.AsSpan().SequenceEqual(digest)) ClearCache();
        _environment = digest;
    }

    internal static bool TryLiteralInput(CommandAst ast, int cursor, out string line, out int pos, out string[] words)
    {
        line = ""; pos = 0; words = [];
        int start = ast.Extent.StartOffset;
        if (ast.Redirections.Count != 0 || ast.InvocationOperator != TokenKind.Unknown ||
            cursor <= ast.CommandElements[0].Extent.EndOffset || cursor < start || cursor - start > 4096) return false;
        var input = ast.Extent.Text;
        pos = cursor - start;
        if (input.Length > 4096 || input.IndexOfAny(['\r','\n']) >= 0) return false;
        if (pos > input.Length)
        {
            var source = ast.Extent.EndScriptPosition.GetFullScript();
            int end = ast.Extent.EndOffset;
            if (source == null || cursor > source.Length || source.AsSpan(end, cursor - end).ContainsAnyExcept(' ', '\t')) return false;
            input += source[end..cursor];
        }
        var values = new List<string>(); bool atEnd = false;
        int previousEnd = 0;
        foreach (var elem in ast.CommandElements)
        {
            string text = elem.Extent.Text;
            // Validate the entire command, including tokens after the caret. PowerShell's AST
            // distinguishes literal punctuation from expressions; gaps may contain block comments.
            if (elem is not (ConstantExpressionAst or CommandParameterAst { Argument: null }) || text == "--%" || text.Any(char.IsControl) ||
                elem is StringConstantExpressionAst s && s.Value.Any(char.IsControl) ||
                input.AsSpan(previousEnd, elem.Extent.StartOffset - start - previousEnd).ContainsAnyExcept(' ', '\t')) return false;
            previousEnd = elem.Extent.EndOffset - start;
            if (atEnd || elem == ast.CommandElements[0] || elem.Extent.StartOffset > cursor) continue;
            atEnd = cursor <= elem.Extent.EndOffset;
            if (cursor < elem.Extent.EndOffset)
            {
                text = text[..(cursor - elem.Extent.StartOffset)];
                if (!TryLiteralPrefix(text, out text)) return false;
            }
            else if (elem is StringConstantExpressionAst literal) text = literal.Value;
            values.Add(text);
        }
        if (!atEnd) values.Add("");
        words = values.ToArray(); line = input; return true;
    }

    private static bool TryLiteralPrefix(string raw, out string value)
    {
        value = raw;
        if (raw.IndexOfAny(['\'', '"', '`']) < 0) return true;
        // Argument-mode parsing also handles doubled quotes and mixed --key='partial value'.
        // An open quote at the caret is normal. Never expand/evaluate the prefix.
        var tree = Parser.ParseInput("x " + raw, out _, out _);
        if (tree.EndBlock.Statements is not [PipelineAst { PipelineElements: [CommandAst { CommandElements: [_, StringConstantExpressionAst literal] }] }] ||
            literal.Extent.Text != raw) return false;
        value = literal.Value;
        return true;
    }

    private PSObject? Invoke(Entry entry, string exe, string cwd, string line, int pos, string word, string[] words)
    {
        long epoch; Runspace worker; bool open, initialize;
        using var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        lock (_gate)
        {
            // Close the race where the prompt ends just before the fallback starts work.
            if (_query?.IsShutdown == true) throw new OperationCanceledException();
            epoch = _epoch; open = _worker == null;
            if (open)
            {
                // This public PS7 factory isn't in the cross-version PowerShellStandard reference.
                // Allocate (but don't open) the connection on the host, then open it on our timed task.
                var parts = ScriptBlock.Create(@"
                    $p = [Management.Automation.Runspaces.PowerShellProcessInstance]::new()
                    try {
                        if ([IO.Path]::GetFileName($p.Process.StartInfo.FileName) -ine 'pwsh.exe') { throw 'Expected pwsh.exe' }
                        $p; $p.Process; [runspacefactory]::CreateOutOfProcessRunspace($null,$p)
                    } catch { $p.Dispose(); throw }").Invoke();
                _child = (IDisposable)parts[0].BaseObject;
                _process = (Process)parts[1].BaseObject;
                _worker = (Runspace)parts[2].BaseObject;
            }
            worker = _worker!; initialize = !_initialized; _invoking = cancel;
        }
        // Open, process launch and remote pipeline invocation all share the same deadline.
        var task = Task.Run(() => {
            lock (_gate) { if (_epoch != epoch) throw new OperationCanceledException(); }
            if (open) worker.Open();
            using var ps = PowerShell.Create(); ps.Runspace = worker;
            lock (_gate) { if (_epoch != epoch) throw new OperationCanceledException(); }
            if (initialize)
            {
                ps.AddScript(File.ReadAllText(Path.Combine(_directory, "NativeAdapterWorker.ps1")), useLocalScope: false).Invoke();
                if (ps.HadErrors) throw new InvalidOperationException("Adapter worker initialization failed.");
                ps.Commands.Clear();
                lock (_gate) { if (_epoch != epoch) throw new OperationCanceledException(); _initialized = true; }
            }
            var result = ps.AddCommand("Invoke-AdapterWorker").AddArgument(entry.Name).AddArgument(exe).AddArgument(entry.Kind)
                .AddArgument(entry.Arguments ?? []).AddArgument(cwd).AddArgument(line).AddArgument(pos).AddArgument(word).AddArgument(words).Invoke();
            return result.Count == 1 ? result[0] : null;
        });
        try { return task.WaitAsync(Deadline, token).GetAwaiter().GetResult(); }
        catch { Abort(epoch); throw; }
        finally { lock (_gate) { if (_epoch == epoch) _invoking = null; } }
    }

    // Only invalidate an active worker on prompt shutdown. Ordinary successful submissions
    // keep the idle child and its provider cache alive across prompts.
    internal void CancelActive()
    {
        long epoch; lock (_gate) { if (_invoking == null) return; epoch = _epoch; }
        Abort(epoch);
    }
    private void Abort(long? expected = null)
    {
        Runspace? worker; IDisposable? child; Process? process;
        lock (_gate)
        {
            if (expected.HasValue && _epoch != expected.Value) return;
            _epoch++; worker = _worker; child = _child; process = _process;
            _invoking?.Cancel(); _invoking = null;
            _worker = null; _child = null; _process = null; _initialized = false;
        }
        // Kill only our private pwsh and its native children, never a process selected by user text.
        try { process?.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        _ = Task.Run(() => { try { worker?.Dispose(); } finally { child?.Dispose(); } });
    }
    private void ClearCache() { Abort(); _attempts.Clear(); _environment = null; }
    public void Dispose() { if (_installed) SetEnabled(false); else ClearCache(); }
}
