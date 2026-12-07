using TheConnectorApp.NativeShell.Companion;

namespace TheConnectorApp.NativeShell;

internal sealed class ShellSessionOwner : IAsyncDisposable
{
    private readonly IShellSessionSource _source;
    private readonly object _gate = new();
    private readonly HashSet<ShellSession> _sessions = [];
    private readonly SemaphoreSlim _openLane = new(1, 1);
    private bool _disposed;
    private bool _available = true;
    private long _invalidationRevision;
    private Task? _disposal;

    public ShellSessionOwner(IShellSessionSource source)
    {
        _source = source;
        source.ShellTransportInvalidated += Invalidate;
    }

    public int ReservedCount { get { lock (_gate) return _sessions.Count; } }
    // Presentation gestures must observe a disconnect even if availability returns
    // before their next UI callback; this does not replace transport generations.
    internal long InvalidationRevision { get { lock (_gate) return _invalidationRevision; } }
    public void NotifyTransportAvailable() { lock (_gate) _available = true; }
    public bool IsAvailable
    {
        get { lock (_gate) return !_disposed && _available && _source.TryCaptureShellTransport(out _); }
    }

    public ShellOwnerSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            ShellTransportCapture? capture = null;
            bool available = !_disposed && _available && _source.TryCaptureShellTransport(out capture) && capture is not null;
            return new(available, available ? capture!.Identity.Generation : 0, _invalidationRevision, _sessions.Count);
        }
    }

    // Opening and closing records retain their slots until actual cleanup completes.
    // A canceled await is not a cancellation of SSH.NET's synchronous constructor.
    public bool TryOpen(int columns, int rows, out ShellSession? session, CancellationToken cancellationToken = default)
        => TryOpenCore(columns, rows, null, null, out session, cancellationToken);

    public bool TryOpen(int columns, int rows, long expectedGeneration, long expectedInvalidationRevision,
        out ShellSession? session, CancellationToken cancellationToken = default)
        => TryOpenCore(columns, rows, expectedGeneration, expectedInvalidationRevision, out session, cancellationToken);

    private bool TryOpenCore(int columns, int rows, long? expectedGeneration, long? expectedRevision,
        out ShellSession? session, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            session = null;
            if (_disposed || !_available || columns < 1 || rows < 1 || cancellationToken.IsCancellationRequested ||
                _sessions.Count >= 3 || expectedRevision is { } revision && revision != _invalidationRevision ||
                !_source.TryCaptureShellTransport(out var capture) || capture is null ||
                expectedGeneration is { } generation && generation != capture.Identity.Generation)
                return false;
            ShellSession? reserved = null;
            // Preserve owner -> manager ordering and bind reservation to the
            // validated capture. Start only schedules work; no network under gates.
            bool current = capture.UseIfCurrent(() =>
            {
                reserved = new ShellSession(_gate, capture, ReleaseCompletedSessions);
                _sessions.Add(reserved);
                reserved.Start(_openLane, columns, rows, cancellationToken);
            });
            session = reserved;
            return current;
        }
    }

    private void ReleaseCompletedSessions()
    {
        lock (_gate) _sessions.RemoveWhere(session => session.CleanupFinished);
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _invalidationRevision++;
            _available = false;
            foreach (var session in _sessions) session.End(ShellEndReason.TransportChanged, "SSH connection changed.", discardOutput: true);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal is not null) return new ValueTask(_disposal);
            _disposed = true;
            _source.ShellTransportInvalidated -= Invalidate;
            Invalidate();
            _disposal = DisposeOpenLaneAsync(Task.WhenAll(_sessions.Select(session => session.Completion)));
            return new ValueTask(_disposal);
        }
    }

    private async Task DisposeOpenLaneAsync(Task sessionsCompleted)
    {
        await sessionsCompleted.ConfigureAwait(false);
        // Every constructing/queued opener has released the serial lane now.
        _openLane.Dispose();
    }
}
