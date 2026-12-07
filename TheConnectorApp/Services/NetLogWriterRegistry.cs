namespace TheConnectorApp.Services;

internal enum NetLogStreamKind
{
    Traffic,
    Messages,
    App,
    Errors,
}

/// <summary>
/// Owns the four unified-log writers and their one-way app-lifetime shutdown.
/// A writer acquired before shutdown may race with disposal safely because
/// <see cref="NetLogWriter.Enqueue"/> tolerates that boundary; once shutdown
/// wins, no writer can be created or acquired again.
/// </summary>
internal sealed class NetLogWriterRegistry : IDisposable
{
    private readonly object _gate = new();
    private readonly string _trafficPath;
    private readonly string _messagesPath;
    private readonly string _appPath;
    private readonly string _errorsPath;
    private long _maxSizeBytes;
    private int _maxBackups;
    private int _errorBackups;
    private NetLogWriter? _traffic;
    private NetLogWriter? _messages;
    private NetLogWriter? _app;
    private NetLogWriter? _errors;
    private int _stopped;

    public NetLogWriterRegistry(
        string trafficPath,
        string messagesPath,
        string appPath,
        string errorsPath,
        long maxSizeBytes,
        int maxBackups,
        int errorBackups)
    {
        _trafficPath = trafficPath;
        _messagesPath = messagesPath;
        _appPath = appPath;
        _errorsPath = errorsPath;
        _maxSizeBytes = maxSizeBytes;
        _maxBackups = maxBackups;
        _errorBackups = errorBackups;
    }

    public NetLogWriter? Get(NetLogStreamKind stream)
    {
        if (Volatile.Read(ref _stopped) != 0) return null;

        var writer = ReadWriter(stream);
        if (writer is not null) return writer;

        lock (_gate)
        {
            if (_stopped != 0) return null;
            EnsureInitialized();
            return ReadWriter(stream);
        }
    }

    public void ApplyConfig(long maxSizeBytes, int maxBackups, int errorBackups)
    {
        lock (_gate)
        {
            if (_stopped != 0) return;
            _maxSizeBytes = maxSizeBytes;
            _maxBackups = maxBackups;
            _errorBackups = errorBackups;
            _traffic?.ApplyConfig(maxSizeBytes, maxBackups);
            _messages?.ApplyConfig(maxSizeBytes, maxBackups);
            _app?.ApplyConfig(maxSizeBytes, maxBackups);
            _errors?.ApplyConfig(maxSizeBytes, errorBackups);
        }
    }

    public void Shutdown()
    {
        NetLogWriter? traffic;
        NetLogWriter? messages;
        NetLogWriter? app;
        NetLogWriter? errors;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

            traffic = _traffic;
            messages = _messages;
            app = _app;
            errors = _errors;
            _traffic = null;
            _messages = null;
            _app = null;
            _errors = null;
        }

        traffic?.Dispose();
        messages?.Dispose();
        app?.Dispose();
        errors?.Dispose();
    }

    public void Dispose() => Shutdown();

    private NetLogWriter? ReadWriter(NetLogStreamKind stream) => stream switch
    {
        NetLogStreamKind.Traffic => Volatile.Read(ref _traffic),
        NetLogStreamKind.Messages => Volatile.Read(ref _messages),
        NetLogStreamKind.App => Volatile.Read(ref _app),
        NetLogStreamKind.Errors => Volatile.Read(ref _errors),
        _ => throw new ArgumentOutOfRangeException(nameof(stream)),
    };

    private void EnsureInitialized()
    {
        if (_traffic is not null) return;

        NetLogWriter? errors = null;
        NetLogWriter? traffic = null;
        NetLogWriter? messages = null;
        NetLogWriter? app = null;
        try
        {
            errors = new NetLogWriter(
                _errorsPath, ndjson: false, _maxSizeBytes, _errorBackups);
            traffic = new NetLogWriter(
                _trafficPath, ndjson: true, _maxSizeBytes, _maxBackups);
            messages = new NetLogWriter(
                _messagesPath, ndjson: false, _maxSizeBytes, _maxBackups);
            app = new NetLogWriter(
                _appPath, ndjson: false, _maxSizeBytes, _maxBackups);

            // Capture the owned error writer directly. Shutdown nulls the
            // registry fields before draining, so field-based lambdas could
            // otherwise race into a null reference during the final tee.
            traffic.OnError += errors.Enqueue;
            messages.OnError += errors.Enqueue;
            app.OnError += errors.Enqueue;

            _errors = errors;
            _traffic = traffic;
            _messages = messages;
            _app = app;
        }
        catch
        {
            try { traffic?.Dispose(); } catch { }
            try { messages?.Dispose(); } catch { }
            try { app?.Dispose(); } catch { }
            try { errors?.Dispose(); } catch { }
            throw;
        }
    }
}
