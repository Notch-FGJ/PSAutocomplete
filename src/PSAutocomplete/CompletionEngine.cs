using System.Management.Automation;

namespace PSAutocomplete;

internal sealed record CompletionItem(
    string CompletionText,
    string ListItemText,
    string ToolTip,
    CompletionResultType ResultType);

internal sealed record CompletionSnapshot(
    long Revision,
    string InputText,
    int Cursor,
    int ReplacementIndex,
    int ReplacementLength,
    IReadOnlyList<CompletionItem> Items)
{
    public bool Matches(long revision, string text, int cursor) => Revision == revision && Cursor == cursor
        && string.Equals(InputText, text, StringComparison.Ordinal);

    public bool HasValidRange => Items.Count == 0 || (ReplacementIndex >= 0 && ReplacementIndex <= InputText.Length &&
        ReplacementLength >= 0 && ReplacementLength <= InputText.Length - ReplacementIndex &&
        !SplitsPair(InputText, ReplacementIndex) && !SplitsPair(InputText, ReplacementIndex + ReplacementLength));

    private static bool SplitsPair(string text, int index) => index > 0 && index < text.Length
        && char.IsSurrogatePair(text[index - 1], text[index]);
}

internal sealed class CompletionEngine : IDisposable
{
    private readonly record struct CompletionRequest(string Text, int Cursor, long Revision, bool AllowEmpty);

    private readonly object _lock = new();
    private readonly AutoResetEvent _requestSignal = new(false);
    private readonly ManualResetEventSlim _shutdownEvent = new(false);

    private CompletionRequest? _pending;
    private PowerShell? _activePs;
    private volatile bool _shutdown;

    public bool IsShutdown => _shutdown;

    public void Request(string text, int cursor, long revision, bool allowEmpty = false)
    {
        if (_shutdown)
            return;

        lock (_lock)
        {
            _pending = new CompletionRequest(text, cursor, revision, allowEmpty);
        }
        _requestSignal.Set();
    }

    public void SignalShutdown()
    {
        PowerShell? ps;
        lock (_lock)
        {
            if (_shutdown) return;
            _shutdown = true;
            ps = _activePs;
        }
        _shutdownEvent.Set();
        _requestSignal.Set();
        if (ps is not null) Stop(ps);
    }

    private static void Stop(PowerShell ps)
    {
        try { ps.Stop(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Stop races normal pipeline completion/disposal. In particular, do
            // not let a stop failure escape the invocation-state worker thread.
        }
    }

    /// <summary>
    /// Runs on the PowerShell host thread (owning the current Runspace) until shutdown.
    /// Executes CommandCompletion.CompleteInput safely inside a nested pipeline.
    /// </summary>
    public void RunHostLoop(Action<CompletionSnapshot> onResult)
    {
        PSVariableIntrinsics? variables = null;
        while (!_shutdown)
        {
            _requestSignal.WaitOne();
            if (_shutdown)
                break;

            // Brief coalescing window so rapid keystrokes collapse into the latest revision.
            if (_shutdownEvent.Wait(18))
                break;

            CompletionRequest? req;
            lock (_lock)
            {
                req = _pending;
                _pending = null;
            }

            if (req is null)
                continue;

            CompletionRequest r = req.Value;
            if (!r.AllowEmpty && string.IsNullOrWhiteSpace(r.Text))
            {
                onResult(new CompletionSnapshot(r.Revision, r.Text, r.Cursor, r.Cursor, 0, []));
                continue;
            }

            // CurrentRunspace is intentional: restore the real global variable (including
            // its absence), not a local shadow in an individual CLI completer.
            variables ??= ((EngineIntrinsics)ScriptBlock.Create("$ExecutionContext").Invoke()[0].BaseObject).SessionState.PSVariable;
            var snapshot = ExecuteNativeCompletion(r, variables);
            if (!_shutdown && snapshot is not null)
                onResult(snapshot);
        }
    }

    private CompletionSnapshot? ExecuteNativeCompletion(CompletionRequest req, PSVariableIntrinsics variables)
    {
        const string exitCode = "global:LASTEXITCODE";
        var original = variables.Get(exitCode);
        object? saved = original?.Value;
        using var ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        // Stop can race the transition from NotStarted to Running. Never stop a
        // pipeline synchronously from its own invocation-state callback.
        ps.InvocationStateChanged += (_, args) =>
        {
            if (_shutdown && args.InvocationStateInfo.State == PSInvocationState.Running)
                ThreadPool.QueueUserWorkItem(_ => Stop(ps));
        };
        lock (_lock)
        {
            if (_shutdown)
                return null;
            _activePs = ps;
        }

        try
        {
            CommandCompletion cc = CommandCompletion.CompleteInput(
                req.Text,
                req.Cursor,
                options: null,
                powershell: ps);

            var items = new List<CompletionItem>(cc.CompletionMatches.Count);
            foreach (CompletionResult match in cc.CompletionMatches)
            {
                string listText = string.IsNullOrEmpty(match.ListItemText)
                    ? match.CompletionText
                    : match.ListItemText;
                items.Add(new CompletionItem(
                    match.CompletionText,
                    listText,
                    match.ToolTip ?? string.Empty,
                    match.ResultType));
            }

            return new CompletionSnapshot(
                req.Revision,
                req.Text,
                req.Cursor,
                cc.ReplacementIndex,
                cc.ReplacementLength,
                items);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A broken third-party provider must not end the user's input loop.
            return new CompletionSnapshot(req.Revision, req.Text, req.Cursor, req.Cursor, 0, []);
        }
        finally
        {
            var current = variables.Get(exitCode);
            if (original is null && current is not null) variables.Remove(exitCode);
            else if (original is not null && (current is null || !Equals(saved, current.Value))) variables.Set(exitCode, saved);
            lock (_lock)
            {
                if (ReferenceEquals(_activePs, ps))
                    _activePs = null;
            }
        }
    }

    public void Dispose()
    {
        SignalShutdown();
        _requestSignal.Dispose();
        _shutdownEvent.Dispose();
    }
}
