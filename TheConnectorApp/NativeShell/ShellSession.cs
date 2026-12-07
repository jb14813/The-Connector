using System.Text;
using System.Diagnostics.CodeAnalysis;
using TheConnectorApp.NativeShell.Companion;

namespace TheConnectorApp.NativeShell;

internal enum ShellSessionState { Opening, Open, Ended }

/// <summary>A single generation-bound PTY. Ended is immediate; Completion includes real cleanup.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The owned work semaphore is disposed only after reader/writer/channel cleanup; Close initiates this lifetime and Completion observes it.")]
internal sealed class ShellSession
{
    private const int OutputLimit = 1024 * 1024;
    private const int InputLimit = 64 * 1024;
    private readonly object _gate;
    private ShellTransportCapture? _capture;
    private Action? _release;
    private readonly Queue<string> _input = [];
    private readonly StringBuilder _output = new();
    private readonly SemaphoreSlim _work = new(0, 1);
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ShellSessionState _state;
    private IShellChannel? _channel;
    private Task? _close;
    private int _pendingInput;
    private (int Columns, int Rows)? _resize;
    private CancellationToken _cancellationToken;
    private ShellSessionEnd? _endInfo;

    internal ShellSession(object gate, ShellTransportCapture capture, Action release)
    {
        _gate = gate;
        _capture = capture;
        _release = release;
        TransportGeneration = capture.Identity.Generation;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public long TransportGeneration { get; }
    public ShellSessionState State { get { lock (_gate) return _state; } }
    public Task<bool> Ready => _ready.Task;
    public Task<string> Ended => _ended.Task;
    public ShellSessionEnd? EndInfo { get { lock (_gate) return _endInfo; } }
    public Task Completion => _completion.Task;
    public int PendingOutputCharacters { get { lock (_gate) return _output.Length; } }
    internal bool CleanupFinished { get; private set; }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "PTY factory errors are sanitized at this session boundary and cannot escape onto the UI or affect the shared client.")]
    [SuppressMessage("Reliability", "CA1849:Call async methods when in an async method", Justification = "Cancellation registration disposal runs on the cleanup worker outside the owner gate, never on the UI; it must complete before releasing retained session references.")]
    internal void Start(SemaphoreSlim openLane, int columns, int rows, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        // The registration only invalidates/signals. It never closes a channel on its caller.
        var registration = cancellationToken.Register(() => End(ShellEndReason.Canceled, "Shell canceled.", discardOutput: true));
        _ = Task.Run(async () =>
        {
            Task reader = Task.CompletedTask, writer = Task.CompletedTask;
            try
            {
                await openLane.WaitAsync().ConfigureAwait(false);
                try
                {
                    lock (_gate)
                        if (!CanUseTransport()) return;
                    // No owner/manager lock while waiting inside SSH.NET. Retain this
                    // reservation and serial-open permit through the real factory return.
                    var channel = _capture!.Open(columns, rows);
                    lock (_gate)
                    {
                        _channel = channel;
                        bool published = false;
                        if (_state != ShellSessionState.Ended && !_cancellationToken.IsCancellationRequested)
                            _capture.UseIfCurrent(() =>
                            {
                                _state = ShellSessionState.Open;
                                reader = Task.Factory.StartNew(ReadLoop, CancellationToken.None,
                                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                                writer = Task.Run(WriteLoopAsync);
                                published = true;
                                _ready.TrySetResult(true);
                            });
                        if (!published) End(_cancellationToken.IsCancellationRequested ? ShellEndReason.Canceled : ShellEndReason.TransportChanged,
                            "SSH connection changed.", discardOutput: true);
                        if (_state == ShellSessionState.Ended) StartClose();
                    }
                }
                finally { openLane.Release(); }
                await _ended.Task.ConfigureAwait(false);
            }
            catch { End(ShellEndReason.OpenFailed, "Shell could not be opened.", discardOutput: true); }
            finally
            {
                Task close;
                lock (_gate)
                {
                    if (_state != ShellSessionState.Ended) End(ShellEndReason.Closed, "Shell ended.", discardOutput: false);
                    StartClose();
                    close = _close ?? Task.CompletedTask;
                }
                await close.ConfigureAwait(false);
                await Task.WhenAll(reader, writer).ConfigureAwait(false);
                registration.Dispose();
                lock (_gate)
                {
                    _channel = null;
                    _capture = null; // Retained ended UI must not retain the shared client.
                    _cancellationToken = default;
                    CleanupFinished = true;
                    _release!();
                    _release = null;
                    _completion.TrySetResult();
                }
                _work.Dispose();
            }
        }, CancellationToken.None); // Cleanup must run even when the caller cancels before scheduling.
    }

    // All state gates are owner gate -> manager gate. Manager invalidation events
    // run only after releasing its lock. Neither gate ever spans network I/O.
    private bool CanUseTransport()
    {
        if (_state == ShellSessionState.Ended) return false;
        if (_cancellationToken.IsCancellationRequested || _capture?.UseIfCurrent(() => { }) != true)
        {
            End(_cancellationToken.IsCancellationRequested ? ShellEndReason.Canceled : ShellEndReason.TransportChanged,
                "SSH connection changed.", discardOutput: true);
            return false;
        }
        return true;
    }

    public bool TryQueueInput(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            if (_state != ShellSessionState.Open || !CanUseTransport()) return false;
            if (text.Length > InputLimit - _pendingInput)
            {
                End(ShellEndReason.InputLimit, "Shell input limit exceeded.", discardOutput: true);
                return false;
            }
            if (text.Length == 0) return true;
            _input.Enqueue(text);
            _pendingInput += text.Length;
            SignalWork();
            return true;
        }
    }

    public void Resize(int columns, int rows)
    {
        if (columns < 1 || rows < 1) return;
        lock (_gate)
        {
            if (!CanUseTransport()) return;
            _resize = (columns, rows);
            SignalWork();
        }
    }

    public string DrainOutput(int maxCharacters = 32 * 1024)
    {
        lock (_gate)
        {
            if (_state != ShellSessionState.Ended && !CanUseTransport()) return string.Empty;
            int count = Math.Min(_output.Length, Math.Clamp(maxCharacters, 0, 32 * 1024));
            if (count > 0 && char.IsHighSurrogate(_output[count - 1])) count--;
            if (count == 0) return string.Empty;
            var result = _output.ToString(0, count);
            _output.Remove(0, count);
            return result;
        }
    }

    public void Close() => End(ShellEndReason.Closed, "Shell closed.", discardOutput: true);

    internal void End(ShellEndReason endReason, string reason, bool discardOutput)
    {
        lock (_gate)
        {
            if (discardOutput)
            {
                _output.Clear();
                if (_endInfo is { } ended) _endInfo = ended with { DiscardOutput = true };
            }
            if (_state == ShellSessionState.Ended) return;
            _state = ShellSessionState.Ended;
            _endInfo = new(endReason, discardOutput);
            _input.Clear();
            _pendingInput = 0;
            _resize = null;
            _ready.TrySetResult(false);
            _ended.TrySetResult(reason);
            SignalWork();
            StartClose();
        }
    }

    private void SignalWork()
    {
        if (_work.CurrentCount == 0) _work.Release();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Cleanup of this owned channel is best effort and must not fault cleanup of sibling shells or the shared client.")]
    private void StartClose()
    {
        if (_channel is null || _close is not null) return;
        var channel = _channel;
        // Independent of the serialized writer: disposing the channel can unblock
        // its read/write. Never dispose the authenticated client from a shell.
        _close = Task.Run(() => { try { channel.Dispose(); } catch { } });
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Remote read failures terminate only this session with a sanitized reason; exception content is never presented or logged.")]
    private void ReadLoop()
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        try
        {
            while (true)
            {
                int count = _channel!.Stream.Read(bytes, 0, bytes.Length);
                int decoded = decoder.GetChars(bytes, 0, count, chars, 0, flush: count == 0);
                lock (_gate)
                {
                    if (!CanUseTransport()) return;
                    // Publication and manager identity validation share the manager's
                    // gate too; detach cannot cross between the check and enqueue.
                    if (!_capture!.UseIfCurrent(() =>
                    {
                        if (decoded > OutputLimit - _output.Length)
                            End(ShellEndReason.OutputLimit, "Shell output limit exceeded.", discardOutput: true);
                        else _output.Append(chars, 0, decoded);
                    }))
                    {
                        End(ShellEndReason.TransportChanged, "SSH connection changed.", discardOutput: true);
                        return;
                    }
                    if (_state == ShellSessionState.Ended) return;
                    if (count == 0)
                    {
                        End(ShellEndReason.Eof, "Remote shell ended.", discardOutput: false);
                        return;
                    }
                }
            }
        }
        catch { End(ShellEndReason.ReadFailed, "Shell output read failed.", discardOutput: false); }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Remote write/resize failures terminate only this session with a sanitized reason.")]
    [SuppressMessage("Reliability", "CA1849:Call async methods when in an async method", Justification = "SSH.NET synchronous write/flush and PTY resize deliberately share this off-UI serial worker to preserve ordered non-overlapping channel operations.")]
    private async Task WriteLoopAsync()
    {
        var encoder = Encoding.UTF8.GetEncoder();
        try
        {
            while (true)
            {
                await _work.WaitAsync().ConfigureAwait(false);
                while (true)
                {
                    string? text = null;
                    (int Columns, int Rows)? resize;
                    lock (_gate)
                    {
                        if (!CanUseTransport()) return;
                        resize = _resize;
                        _resize = null;
                        if (resize is null && _input.TryDequeue(out text)) _pendingInput -= text.Length;
                        if (resize is null && text is null) break;
                    }
                    // Already dispatched bytes can reach only this old PTY, never a
                    // replacement client's shell. Close may run concurrently by design.
                    if (resize is { } size) _channel!.Resize(size.Columns, size.Rows);
                    else
                    {
                        var bytes = new byte[Encoding.UTF8.GetMaxByteCount(text!.Length)];
                        int count = encoder.GetBytes(text.AsSpan(), bytes.AsSpan(), flush: false);
                        if (count > 0)
                        {
                            _channel!.Stream.Write(bytes, 0, count);
                            _channel.Stream.Flush();
                        }
                    }
                }
            }
        }
        catch { End(ShellEndReason.WriteFailed, "Shell input or resize failed.", discardOutput: false); }
    }
}
