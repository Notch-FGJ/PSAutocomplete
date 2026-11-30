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
    IReadOnlyList<CompletionItem> Items);

internal sealed class CompletionEngine : IDisposable
{
    private readonly record struct CompletionRequest(string Text, int Cursor, long Revision, bool AllowEmpty);

    private readonly object _lock = new();
    private readonly AutoResetEvent _requestSignal = new(false);
    private readonly ManualResetEventSlim _shutdownEvent = new(false);

    private CompletionRequest? _pending;
    private PowerShell? _activePs;
    private volatile bool _shutdown;
    private volatile bool _isBusy;

    public bool IsBusy => _isBusy;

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
        _shutdown = true;
        _shutdownEvent.Set();
        _requestSignal.Set();

        PowerShell? ps;
        lock (_lock)
        {
            ps = _activePs;
        }
        if (ps is not null)
        {
            try
            {
                ps.Stop();
            }
            catch
            {
                // Ignore race when pipeline is already finishing.
            }
        }
    }

    /// <summary>
    /// Runs on the PowerShell host thread (owning the current Runspace) until shutdown.
    /// Executes CommandCompletion.CompleteInput safely inside a nested pipeline.
    /// </summary>
    public void RunHostLoop(Action<CompletionSnapshot> onResult)
    {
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

            _isBusy = true;
            try
            {
                var snapshot = ExecuteNativeCompletion(r);
                if (!_shutdown && snapshot is not null)
                    onResult(snapshot);
            }
            finally
            {
                _isBusy = false;
            }
        }
    }

    private CompletionSnapshot? ExecuteNativeCompletion(CompletionRequest req)
    {
        using var ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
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
        catch
        {
            return null;
        }
        finally
        {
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
