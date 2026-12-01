using System.Management.Automation;

namespace PSAutocomplete;

internal sealed class CompletionEngine(bool appendDirectorySeparator = true, NativeAdapterSession? adapters = null) : IDisposable
{
    private readonly object _lock = new();
    private readonly AutoResetEvent _requestSignal = new(false);
    private readonly ManualResetEventSlim _shutdownEvent = new(false);

    private CompletionRequest? _pending;
    private PowerShell? _activePs;
    private volatile bool _shutdown;

    public bool IsShutdown => _shutdown;

    public void Request(string text, int cursor, long revision, bool allowEmpty = false)
        => Request(new CompletionRequest(text, cursor, revision, allowEmpty));

    public void Request(CompletionRequest request)
    {
        if (_shutdown) return;
        lock (_lock) _pending = request;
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
        if (ps is not null) { adapters?.CancelActive(); Stop(ps); }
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
            adapters?.BeginCompletion(this);
            CommandCompletion cc = CommandCompletion.CompleteInput(
                req.Text,
                req.Cursor,
                options: null,
                powershell: ps);

            var items = new List<CompletionItem>(cc.CompletionMatches.Count);
            bool hidePaths = req.PathHint == NativePathHint.Suppress || adapters?.SuppressFileFallback == true;
            foreach (CompletionResult match in cc.CompletionMatches)
            {
                // Filter by provider type, not label or spelling. Registered completers can
                // still add options/values, including ones missing from an installed spec.
                if (hidePaths && match.ResultType is CompletionResultType.ProviderItem or CompletionResultType.ProviderContainer) continue;
                items.Add(CompletionItem.FromNative(match));
            }

            var result = new CompletionSnapshot(req.Revision, req.Text, req.Cursor, cc.ReplacementIndex, cc.ReplacementLength, items);
            // Declared path slots use the host's current PowerShell provider/location. The prefix is
            // passed as data, never as script; reuse the cancellable pipeline and exit-code guard.
            if (!_shutdown && req.PathHint is NativePathHint.Lookup path && path.Range.Valid(req.Text) &&
                !(new EditRange(cc.ReplacementIndex, cc.ReplacementLength) == path.Range &&
                  items.Any(i => i.ResultType is CompletionResultType.ProviderItem or CompletionResultType.ProviderContainer)))
            {
                try
                {
                    ps.Commands.Clear();
                    ps.AddScript("param($prefix) [System.Management.Automation.CompletionCompleters]::CompleteFilename($prefix)", useLocalScope: true).AddArgument(path.Prefix);
                    var files = ps.Invoke<CompletionResult>().Select(m => CompletionItem.FromNative(m, path.Range)).ToArray();
                    result = result.Validated().Append(result with { Items = files }, appendDirectorySeparator);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* Keep ordinary native results on provider failure. */ }
            }
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A broken third-party provider must not end the user's input loop.
            return new CompletionSnapshot(req.Revision, req.Text, req.Cursor, req.Cursor, 0, []);
        }
        finally
        {
            adapters?.EndCompletion();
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
