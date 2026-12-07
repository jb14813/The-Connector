using Renci.SshNet;
using TheConnectorApp.Services;

namespace TheConnectorApp.NativeShell;

internal interface ICcsShellSessionSource : IShellSessionSource, IAsyncDisposable
{
    Task<SshConnectResult> ConnectAsync(SshHostKeyIdentity identity, string username, string password, CancellationToken ct);
    void Invalidate();
}

internal interface ICcsShellTransport : IDisposable
{
    event Action? Lost;
    bool IsConnected { get; }
    Task ConnectAsync(CancellationToken ct);
    void Disconnect();
    IShellChannel Open(int columns, int rows);
}

internal sealed class CcsShellSessionSource : ICcsShellSessionSource
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _connectLane = new(1, 1);
    private readonly ISshHostKeyVerifier _verifier;
    private readonly Func<SshHostKeyIdentity, string, string, SshNetHostKeyGate, ICcsShellTransport> _factory;
    private readonly TimeSpan _timeout;
    private readonly HashSet<CancellationTokenSource> _requests = new();
    private readonly HashSet<Task> _notifications = new();
    private readonly List<Task> _operations = new(), _cleanup = new();
    private Entry? _current, _pending;
    private long _revision, _generation;
    private bool _disposed;
    private Task? _disposeTask;

    public CcsShellSessionSource(ISshHostKeyVerifier verifier)
        : this(verifier, (identity, username, password, gate) => new SshTransport(identity, username, password, gate)) { }

    internal CcsShellSessionSource(ISshHostKeyVerifier verifier,
        Func<SshHostKeyIdentity, string, string, SshNetHostKeyGate, ICcsShellTransport> factory,
        TimeSpan? timeout = null)
    {
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public event Action? ShellTransportInvalidated;

    public Task<SshConnectResult> ConnectAsync(SshHostKeyIdentity identity, string username, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(new SshConnectResult(false, "CCS shell is closed."));
            var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            request.CancelAfter(_timeout);
            _requests.Add(request);
            var revision = _revision; // Freeze at admission, not after waiting for the lane.
            var notifications = Task.WhenAll(_notifications);
            var operation = Task.Run(() => ConnectCoreAsync(identity, username, password, revision, notifications, request));
            _operations.RemoveAll(task => task.IsCompleted);
            _operations.Add(operation);
            return operation;
        }
    }

    private async Task<SshConnectResult> ConnectCoreAsync(SshHostKeyIdentity identity, string username, string password,
        long revision, Task notifications, CancellationTokenSource request)
    {
        var token = request.Token;
        var entered = false;
        try
        {
            // A previous epoch's event must reach every owner before this request
            // can publish and let its caller announce availability for a new epoch.
            await notifications.WaitAsync(token).ConfigureAwait(false);
            await _connectLane.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            Entry? previous;
            lock (_gate)
            {
                CheckCurrent(revision, token);
                if (_current is { } connected && connected.Identity == identity && connected.Username == username && connected.Transport.IsConnected)
                    return new(true, null);
                previous = _current;
                _current = null;
                if (previous is not null) revision = ++_revision;
            }
            if (previous is not null)
            {
                var cleanup = QueueClose(previous);
                ShellTransportInvalidated?.Invoke();
                await cleanup.ConfigureAwait(false);
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                lock (_gate) CheckCurrent(revision, token);
                var hostKey = new SshNetHostKeyGate(_verifier, identity, NetLogCategory.Ssh, null, "ccs-shell");
                var entry = new Entry(_factory(identity, username, password, hostKey), identity, username);
                entry.Transport.Lost += () => OnLost(entry);
                var published = false;
                Exception? failure = null;
                try
                {
                    lock (_gate)
                    {
                        CheckCurrent(revision, token);
                        _pending = entry;
                    }
                    using (token.Register(() => { _ = QueueClose(entry); }))
                    {
                        try { await entry.Transport.ConnectAsync(token).ConfigureAwait(false); }
                        finally { entry.ConnectFinished.TrySetResult(); }
                    }
                    lock (_gate)
                    {
                        CheckCurrent(revision, token);
                        if (_pending != entry || !entry.Transport.IsConnected)
                            throw new IOException("CCS SSH connection closed during authentication.");
                        entry.Generation = ++_generation;
                        _current = entry;
                        _pending = null;
                        published = true;
                    }
                    return new(true, null);
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    entry.ConnectFinished.TrySetResult();
                    if (!published)
                    {
                        lock (_gate) { if (_pending == entry) _pending = null; }
                        await QueueClose(entry).ConfigureAwait(false);
                    }
                }
                lock (_gate) CheckCurrent(revision, token);
                if (attempt == 0 && hostKey.HasPendingApproval)
                {
                    // Match the existing CCS trust flow: human approval is outside the
                    // network deadline, while caller/epoch cancellation remains active.
                    request.CancelAfter(Timeout.InfiniteTimeSpan);
                    lock (_gate) CheckCurrent(revision, token);
                    bool accepted;
                    try { accepted = hostKey.PromptForPendingApproval(); }
                    finally { request.CancelAfter(_timeout); }
                    if (accepted) continue; // The retry verifies the key again.
                }
                return new(false, hostKey.HasPendingApproval ? "SSH host key was not trusted." : failure?.Message ?? "CCS SSH connection failed.");
            }
            return new(false, "CCS SSH connection failed.");
        }
        catch (OperationCanceledException) { return new(false, "CCS shell connection was canceled or expired."); }
        catch (Exception ex) { return new(false, ex.Message); }
        finally
        {
            if (entered) _connectLane.Release();
            lock (_gate) _requests.Remove(request);
            request.Dispose();
        }
    }

    private void CheckCurrent(long revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || _revision != revision) throw new OperationCanceledException("CCS transport was invalidated.");
    }

    public bool TryCaptureShellTransport(out ShellTransportCapture? capture)
    {
        Entry? lost = null;
        lock (_gate)
        {
            capture = null;
            if (_disposed || _current is not { } entry) return false;
            if (!entry.Transport.IsConnected) lost = entry;
            else
            {
                capture = new(new(entry.Generation), entry.Transport.Open, action =>
                {
                    lock (_gate)
                    {
                        if (_disposed || _current != entry || !entry.Transport.IsConnected) return false;
                        action();
                        return true;
                    }
                });
                return true;
            }
        }
        OnLost(lost);
        return false;
    }

    private void OnLost(Entry entry)
    {
        lock (_gate) { if (_current != entry) return; }
        InvalidateEntry(entry);
    }

    public void Invalidate() => InvalidateEntry(null);

    private void InvalidateEntry(Entry? expected)
    {
        CancellationTokenSource[] requests;
        Entry? current, pending;
        TaskCompletionSource notification;
        lock (_gate)
        {
            if (expected is not null && _current != expected) return;
            notification = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _notifications.Add(notification.Task);
            _revision++;
            current = _current; pending = _pending;
            _current = _pending = null;
            requests = _requests.ToArray();
            // Track teardown atomically with detachment. Dispose must not observe an
            // empty slot before its corresponding physical cleanup has been recorded.
            if (current is not null) _ = QueueClose(current);
            if (pending is not null) _ = QueueClose(pending);
        }
        try
        {
            // Never await the connect lane before canceling/disconnecting its pending client.
            foreach (var request in requests) { try { request.Cancel(); } catch (ObjectDisposedException) { } }
            ShellTransportInvalidated?.Invoke();
        }
        finally
        {
            // No source lock across subscribers (the owner takes owner -> source).
            lock (_gate) _notifications.Remove(notification.Task);
            notification.TrySetResult();
        }
    }

    private Task QueueClose(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Cleanup is not null) return entry.Cleanup;
            entry.Cleanup = Task.Run(async () =>
            {
                try { entry.Transport.Disconnect(); } catch { }
                await entry.ConnectFinished.Task.ConfigureAwait(false);
                try { entry.Transport.Dispose(); } catch { }
            });
            _cleanup.RemoveAll(task => task.IsCompleted);
            _cleanup.Add(entry.Cleanup);
            return entry.Cleanup;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            // Run outside the gate: cancellation callbacks and lifecycle subscribers may reenter.
            _disposeTask = Task.Run(async () =>
            {
                Invalidate();
                Task[] operations;
                lock (_gate) operations = _operations.Concat(_notifications).ToArray();
                await Task.WhenAll(operations).ConfigureAwait(false);
                Task[] cleanup;
                lock (_gate) cleanup = _cleanup.ToArray();
                await Task.WhenAll(cleanup).ConfigureAwait(false);
                _connectLane.Dispose();
            });
            return new(_disposeTask);
        }
    }

    private sealed class Entry(ICcsShellTransport transport, SshHostKeyIdentity identity, string username)
    {
        public ICcsShellTransport Transport { get; } = transport;
        public SshHostKeyIdentity Identity { get; } = identity;
        public string Username { get; } = username;
        public long Generation;
        public TaskCompletionSource ConnectFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Cleanup;
    }

    private sealed class SshTransport : ICcsShellTransport
    {
        private readonly SshConnectionManager.OwnedPasswordConnectionInfo _authentication;
        private readonly Client _client;
        public SshTransport(SshHostKeyIdentity identity, string username, string password, SshNetHostKeyGate gate)
        {
            _authentication = SshConnectionManager.OwnedPasswordConnectionInfo.Create(
                identity.NetworkHost, identity.NetworkPort, username, password, TimeSpan.FromSeconds(15));
            try
            {
                _client = new Client(_authentication.Value, () => Lost?.Invoke());
                _client.HostKeyReceived += (_, e) => gate.HandleHostKeyReceived(e);
                _client.ErrorOccurred += (_, _) => Lost?.Invoke();
            }
            catch { _authentication.Dispose(); throw; }
        }
        public event Action? Lost;
        public bool IsConnected => _client.IsConnected;
        public Task ConnectAsync(CancellationToken ct) => _client.ConnectAsync(ct);
        public void Disconnect() => _client.Disconnect();
        public IShellChannel Open(int columns, int rows) => new Channel(_client.CreateShellStream(
            "xterm-256color", checked((uint)columns), checked((uint)rows), 0, 0, 4096));
        public void Dispose() { try { _client.Dispose(); } finally { _authentication.Dispose(); } }

        private sealed class Client(ConnectionInfo connectionInfo, Action disconnected) : SshClient(connectionInfo)
        {
            protected override void OnDisconnected() { base.OnDisconnected(); disconnected(); }
        }
        private sealed class Channel(ShellStream stream) : IShellChannel
        {
            public Stream Stream => stream;
            public void Resize(int columns, int rows) => stream.ChangeWindowSize(checked((uint)columns), checked((uint)rows), 0, 0);
            public void Dispose() => stream.Dispose();
        }
    }
}
