using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Owns one <see cref="NamedPipeServerStream"/> for one custom FileZilla child process.
/// Frames are length-implicit JSON in PipeTransmissionMode.Message — every WriteAsync is one
/// frame, every ReadAsync returns one frame when IsMessageComplete is true.
///
/// Threading model:
/// <list type="bullet">
/// <item><see cref="StartAsync"/> awaits one client connection, performs the hello/welcome
/// handshake, then spawns two long-running tasks: a reader pump that drains the pipe into
/// <see cref="Inbound"/> and a writer pump that drains <see cref="OutboundChannel"/> into
/// the pipe.</item>
/// <item>Every other API on this class is thread-safe via the <see cref="Channel{T}"/> APIs
/// — call <see cref="Send"/> from any thread.</item>
/// <item>Lifetime is bound to the host's <see cref="CancellationToken"/>; cancellation
/// drains the writer queue, closes the pipe, and joins both pumps.</item>
/// </list>
/// </summary>
internal sealed class IpcPipeHost : IIpcPipeHost
{
    private const int BufferSize = 64 * 1024;
    private const int PipeBufferSize = 1024 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    internal static bool LogWireFramePayloads { get; } =
        IsWireFramePayloadLoggingEnabled(Environment.GetEnvironmentVariable("THECONNECTOR_LOG_IPC_WIRE"));

    public string PipeName { get; }

    private readonly string _sessionLogTag;
    private readonly NamedPipeServerStream _pipe;
    private readonly Channel<JsonDocument> _inbound;
    private readonly Channel<byte[]> _outbound;
    private readonly CancellationTokenSource _cts;
    private readonly object _lifecycleGate = new();
    private readonly int _maxFrameBytes;

    private Task? _readerTask;
    private Task? _writerTask;
    private readonly TimeSpan _handshakeTimeout;
    private int _isConnected;
    private int _disposed;

    internal Action? BeforeConnectedPublicationForTest { get; set; }

    public IpcPipeHost(string pipeName, string sessionLogTag, CancellationToken parentToken)
        : this(pipeName, sessionLogTag, parentToken, ConnectTimeout, IpcProtocolLimits.MaxFrameBytes)
    {
    }

    internal IpcPipeHost(
        string pipeName,
        string sessionLogTag,
        CancellationToken parentToken,
        TimeSpan handshakeTimeout,
        int maxFrameBytes = IpcProtocolLimits.MaxFrameBytes)
    {
        if (handshakeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(handshakeTimeout));
        if (maxFrameBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes));

        PipeName = pipeName;
        _sessionLogTag = sessionLogTag;
        _handshakeTimeout = handshakeTimeout;
        _maxFrameBytes = maxFrameBytes;

        // PipeOptions.Asynchronous is required for ReadAsync/WriteAsync; without it
        // the BCL falls back to a thread-pool stub that defeats the OVERLAPPED I/O the
        // C++ side uses on its end (pipe_client.cpp opens with FILE_FLAG_OVERLAPPED).
        _pipe = CreatePipe(pipeName);

        // Bounded outbound queue — backpressure prevents the SFTP worker from racing
        // ahead of the writer pump and pinning megabytes of progress frames in memory.
        _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity: 256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

        // Inbound is unbounded but the TransferWorker drains it serially, so it never
        // grows beyond the depth of FZ's queue — the C++ side's writer thread is capped
        // by its own condition_variable + queue.
        _inbound = Channel.CreateUnbounded<JsonDocument>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
    }

    // 2026-06-02: restrict the pipe DACL to the current user. fzconnector runs
    // as the same user (we launch it), so this doesn't affect it — it closes the
    // gap where any other process on the machine could connect to the
    // GUID-named pipe and drive file operations (download/upload/delete/rename)
    // against the connected device. Falls back to the default DACL only if the
    // current-user SID can't be resolved.
    private static NamedPipeServerStream CreatePipe(string pipeName)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User;
            if (sid is not null)
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(
                    sid, PipeAccessRights.FullControl, AccessControlType.Allow));
                return NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous,
                    inBufferSize: PipeBufferSize,
                    outBufferSize: PipeBufferSize,
                    pipeSecurity: security);
            }
        }

        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Message,
            PipeOptions.Asynchronous,
            inBufferSize: PipeBufferSize,
            outBufferSize: PipeBufferSize);
    }

    /// <summary>Inbound frames from FileZilla. Drained by TransferWorker.</summary>
    public ChannelReader<JsonDocument> Inbound => _inbound.Reader;

    /// <summary>True once the handshake completes successfully and pumps are running.</summary>
    public bool IsConnected => Volatile.Read(ref _isConnected) != 0;

    /// <summary>
    /// Wait up to <see cref="ConnectTimeout"/> for the FileZilla child to connect, then
    /// wait a separately bounded interval for its <c>hello</c> frame, send our
    /// <c>welcome</c> frame, and start the pumps.
    /// Throws on timeout, malformed handshake, or version mismatch.
    /// </summary>
    public async Task StartAsync()
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        connectCts.CancelAfter(ConnectTimeout);

        try
        {
            await _pipe.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"FZConnector child did not connect to pipe '{PipeName}' within {ConnectTimeout.TotalSeconds:N0}s.");
        }

        // Belt-and-braces: the constructor's PipeTransmissionMode.Message should set
        // ReadMode to Message automatically, but the working test_pipe_server explicitly
        // re-sets it after connect. Match that exactly so we know we're not relying on
        // a constructor default that might shift between BCL versions.
        _pipe.ReadMode = PipeTransmissionMode.Message;

        // Read the hello frame synchronously before starting the reader pump so a
        // malformed handshake fails the launch instead of polluting the inbound queue.
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        handshakeCts.CancelAfter(_handshakeTimeout);

        JsonDocument helloDoc;
        try
        {
            helloDoc = await ReadOneFrameAsync(handshakeCts.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("FZConnector closed the pipe before sending hello.");
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                "FZConnector connected but did not send hello before the handshake timeout.");
        }
        try
        {
            var msg = helloDoc.RootElement.GetProperty("msg").GetString();
            if (msg != IpcMsg.Hello)
            {
                throw new InvalidOperationException(
                    $"Expected '{IpcMsg.Hello}' as first frame, got '{msg}'.");
            }
            var version = helloDoc.RootElement.TryGetProperty("version", out var vEl) ? vEl.GetInt32() : 0;
            if (version != 1)
            {
                throw new InvalidOperationException(
                    $"Unsupported FZConnector IPC protocol version {version} (expected 1).");
            }
        }
        finally
        {
            helloDoc.Dispose();
        }

        // Send welcome before starting the writer pump so it goes out atomically.
        var welcomeBytes = JsonSerializer.SerializeToUtf8Bytes(new WelcomeFrame(1), IpcJson.Options);
        await _pipe.WriteAsync(welcomeBytes, _cts.Token).ConfigureAwait(false);

        BeforeConnectedPublicationForTest?.Invoke();
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(IpcPipeHost));

            var hostToken = _cts.Token;
            hostToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _isConnected, 1);
            _readerTask = Task.Run(() => ReaderLoopAsync(hostToken));
            _writerTask = Task.Run(() => WriterLoopAsync(hostToken));
        }

        NetLog.Info(NetLogCategory.Ipc, _sessionLogTag, "ipc", $"handshake complete (pipe={PipeName})");
    }

    /// <summary>
    /// Non-blocking enqueue — returns false if the channel is full. Use this ONLY
    /// for frames that are safe to drop under load (e.g. <c>transfer_progress</c>).
    /// Control frames (<c>transfer_done</c>, <c>list_result</c>, <c>result</c>,
    /// <c>file_exists</c>) MUST use <see cref="SendBlocking"/> — if they drop,
    /// FZConnector waits forever for a reply that was discarded.
    /// </summary>
    public bool Send<T>(T frame) where T : class
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        return TrySerializeOutboundFrame(frame, "Send", out var bytes, out _) &&
            _outbound.Writer.TryWrite(bytes);
    }

    /// <summary>
    /// Synchronous blocking enqueue. Waits for channel capacity instead of dropping
    /// the frame. Required for control frames that FZConnector is waiting on a reply
    /// for — dropping them causes FZ to hang. Callers must pass a <see cref="CancellationToken"/>
    /// tied to the op so shutdown unblocks the wait.
    /// </summary>
    public bool SendBlocking<T>(T frame, CancellationToken ct) where T : class
        => SendBlockingWithStatus(frame, ct) == IpcSendStatus.Sent;

    public IpcSendStatus SendBlockingWithStatus<T>(T frame, CancellationToken ct) where T : class
    {
        if (Volatile.Read(ref _disposed) != 0) return IpcSendStatus.Unavailable;
        if (!TrySerializeOutboundFrame(frame, "SendBlocking", out var bytes, out var failure))
            return failure;

        try
        {
            _outbound.Writer.WriteAsync(bytes, ct).AsTask().GetAwaiter().GetResult();
            return IpcSendStatus.Sent;
        }
        catch (OperationCanceledException) { return IpcSendStatus.Cancelled; }
        catch (System.Threading.Channels.ChannelClosedException) { return IpcSendStatus.Unavailable; }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, _sessionLogTag, "ipc", $"SendBlocking failed", ex);
            return IpcSendStatus.Failed;
        }
    }

    /// <summary>
    /// Same as <see cref="Send"/> but waits for capacity if the bounded channel is full.
    /// </summary>
    public async ValueTask<bool> SendAsync<T>(T frame, CancellationToken ct) where T : class
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (!TrySerializeOutboundFrame(frame, "SendAsync", out var bytes, out _))
            return false;

        try
        {
            await _outbound.Writer.WriteAsync(bytes, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ChannelClosedException) { return false; }
    }

    private bool TrySerializeOutboundFrame<T>(
        T frame,
        string operation,
        out byte[] bytes,
        out IpcSendStatus failure)
        where T : class
    {
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(frame, frame.GetType(), IpcJson.Options);
        }
        catch (Exception ex)
        {
            bytes = Array.Empty<byte>();
            failure = IpcSendStatus.Failed;
            NetLog.Error(NetLogCategory.Ipc, _sessionLogTag, "ipc", $"{operation} serialize failed", ex);
            return false;
        }

        if (bytes.Length > _maxFrameBytes)
        {
            var byteCount = bytes.Length;
            bytes = Array.Empty<byte>();
            failure = IpcSendStatus.FrameTooLarge;
            NetLog.Warn(NetLogCategory.Ipc, _sessionLogTag, "ipc",
                $"{operation} rejected oversized frame ({byteCount}B > {_maxFrameBytes}B cap)");
            return false;
        }

        failure = IpcSendStatus.Sent;
        return true;
    }

    public CancellationToken HostToken => _cts.Token;

    public async ValueTask DisposeAsync()
    {
        Task[] pumps;
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Volatile.Write(ref _disposed, 1);
            Volatile.Write(ref _isConnected, 0);
            pumps = new[] { _readerTask, _writerTask }
                .Where(t => t is not null)
                .Cast<Task>()
                .ToArray();
        }

        try { _cts.Cancel(); } catch { }

        // Closing the writer drains its loop. The reader loop exits on read failure
        // (which CancelAfter or pipe close triggers).
        _outbound.Writer.TryComplete();
        _inbound.Writer.TryComplete();

        // Wait briefly for both pumps; if they don't exit we tear down anyway.
        try
        {
            if (pumps.Length > 0)
                await Task.WhenAny(Task.WhenAll(pumps), Task.Delay(2000)).ConfigureAwait(false);
        }
        catch { }

        try { _pipe.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }

        // Drain any inbound frames the reader posted between shutdown and now —
        // JsonDocument owns a pooled buffer that must be returned.
        while (_inbound.Reader.TryRead(out var stale))
        {
            stale.Dispose();
        }

        NetLog.Info(NetLogCategory.Ipc, _sessionLogTag, "ipc", $"host disposed");
    }

    // -----------------------------------------------------------------------
    // Pumps
    // -----------------------------------------------------------------------

    private async Task ReaderLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _pipe.IsConnected)
            {
                var doc = await ReadOneFrameAsync(ct).ConfigureAwait(false);
                if (doc is null) break;

                if (!_inbound.Writer.TryWrite(doc))
                {
                    doc.Dispose();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, _sessionLogTag, "ipc", $"reader loop crashed", ex);
        }
        finally
        {
            Volatile.Write(ref _isConnected, 0);
            _inbound.Writer.TryComplete();
            try { _cts.Cancel(); } catch { }
        }
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var bytes in _outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!_pipe.IsConnected)
                {
                    // Diagnostic: frame was dequeued but pipe already closed —
                    // dropped before it could reach the wire.
                    NetLog.Warn(NetLogCategory.Ipc, _sessionLogTag, "ipc", FormatWireOutDroppedLog(bytes, LogWireFramePayloads));
                    break;
                }
                try
                {
                    await _pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
                    // Log every frame that leaves the pipe — EXCEPT transfer_progress,
                    // which fires hundreds of times per second during bulk transfers and
                    // fills the 1MB log rotation in ~10 seconds, drowning all other
                    // diagnostics. FZ's progress bar already shows this data to the user.
                    if (LogWireFramePayloads && (bytes.Length < 10 || !ContainsTransferProgress(bytes)))
                    {
                        NetLog.Info(NetLogCategory.Ipc, _sessionLogTag, "ipc", FormatWireOutLog(bytes));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    NetLog.Error(NetLogCategory.Ipc, _sessionLogTag, "ipc", $"writer WriteAsync failed", ex);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        finally
        {
            Volatile.Write(ref _isConnected, 0);
            // Complete the outbound channel writer so any SendBlocking caller that is
            // blocked on WriteAsync(..., CancellationToken.None) unblocks immediately
            // with a channel-closed exception instead of waiting forever.  This matters
            // when FZ's pipe dies at the same time as the SSH tunnel: backed-up progress
            // frames would otherwise keep the finaliser thread stuck indefinitely.
            try { _outbound.Writer.TryComplete(); } catch { }
            try { _cts.Cancel(); } catch { }
        }
    }

    /// <summary>
    /// Fast check for the "transfer_progress" msg type in the raw UTF-8 bytes.
    /// Avoids a full string decode — just scans for the literal bytes.
    /// </summary>
    private static bool ContainsTransferProgress(byte[] bytes)
    {
        // "transfer_progress" in UTF-8 = 17 chars, first char 't' = 0x74
        // We look for "transfer_progress" anywhere in the first 60 bytes (msg field
        // is always near the start). This is a fast scan, not a parse.
        ReadOnlySpan<byte> needle = "transfer_progress"u8;
        return bytes.AsSpan(0, Math.Min(bytes.Length, 60)).IndexOf(needle) >= 0;
    }

    internal static bool IsWireFramePayloadLoggingEnabled(string? value)
    {
        var normalized = value?.Trim();
        return string.Equals(normalized, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "yes", StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatWireOutDroppedLog(byte[] bytes, bool includePayload) =>
        includePayload
            ? $"wire-out DROPPED (pipe disconnected) {bytes.Length}B: {Encoding.UTF8.GetString(bytes)}"
            : $"wire-out DROPPED (pipe disconnected) {bytes.Length}B";

    internal static string FormatWireOutLog(byte[] bytes) =>
        $"wire-out {bytes.Length}B: {Encoding.UTF8.GetString(bytes)}";

    internal static string FormatMalformedFrameLog(int byteCount, string errorMessage, string preview, bool includePayload) =>
        includePayload
            ? $"dropping malformed frame ({byteCount}B): {errorMessage} :: {preview}"
            : $"dropping malformed frame ({byteCount}B): {errorMessage}";

    /// <summary>
    /// Reads exactly one PIPE_READMODE_MESSAGE frame. Returns null when the peer
    /// closes the pipe.
    /// </summary>
    private async Task<JsonDocument?> ReadOneFrameAsync(CancellationToken ct)
    {
        // Outer loop: on malformed JSON we log, drop the frame, and read the next
        // one. Previously this was a recursive call, which risked StackOverflowException
        // if the child sent a stream of bad frames (~1,000 would blow the stack and
        // crash the entire TheConnector process with no recovery).
        while (true)
        {
            var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(BufferSize);
            var pos = 0;
            try
            {
                // Inner loop: accumulate pipe message fragments until IsMessageComplete.
                bool oversized = false;
                while (true)
                {
                    // ArrayPool may return a bucket larger than requested. Bound
                    // the read by logical bytes remaining, not by the physical
                    // array capacity, or that oversized bucket becomes an
                    // accidental extension of the wire contract.
                    int remaining = _maxFrameBytes - pos;
                    if (remaining == 0)
                    {
                        oversized = true;
                        break;
                    }

                    int free = Math.Min(rented.Length - pos, remaining);
                    if (free == 0)
                    {
                        var bigger = System.Buffers.ArrayPool<byte>.Shared.Rent(
                            (int)Math.Min((long)rented.Length * 2, _maxFrameBytes));
                        Buffer.BlockCopy(rented, 0, bigger, 0, pos);
                        System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                        rented = bigger;
                        free = Math.Min(rented.Length - pos, remaining);
                    }

                    int n = await _pipe.ReadAsync(rented.AsMemory(pos, free), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (pos > 0)
                        {
                            // Peer closed mid-frame — surface the truncation instead of
                            // treating a partial frame as a clean close silently.
                            NetLog.Warn(NetLogCategory.Ipc, _sessionLogTag, "ipc",
                                $"pipe closed mid-frame after {pos}B (truncated frame dropped)");
                        }
                        return null; // peer closed
                    }
                    pos += n;
                    if (_pipe.IsMessageComplete) break;
                }

                if (oversized)
                {
                    // Drain the rest of the oversized message off the pipe so the next
                    // read starts at a frame boundary, then drop it. Reuse `rented` as
                    // a throwaway sink so we hold constant memory while draining.
                    while (!_pipe.IsMessageComplete)
                    {
                        int n = await _pipe.ReadAsync(rented.AsMemory(0, rented.Length), ct).ConfigureAwait(false);
                        if (n == 0) return null; // peer closed mid-drain
                    }
                    NetLog.Warn(NetLogCategory.Ipc, _sessionLogTag, "ipc",
                        $"dropping oversized IPC frame (exceeded {_maxFrameBytes / (1024 * 1024)}MB cap)");
                    continue; // outer loop: read the next frame
                }

                // CRITICAL: JsonDocument.Parse(ReadOnlyMemory<byte>) does NOT copy — it
                // holds a reference to the underlying array for lazy property access.
                // Copy the bytes into a standalone array so the JsonDocument's lifetime
                // is independent of the pool buffer.
                var copy = new byte[pos];
                Buffer.BlockCopy(rented, 0, copy, 0, pos);

                try
                {
                    return JsonDocument.Parse(copy);
                }
                catch (JsonException ex)
                {
                    var preview = Encoding.UTF8.GetString(copy, 0, Math.Min(pos, 256));
                    NetLog.Warn(NetLogCategory.Ipc, _sessionLogTag, "ipc",
                        FormatMalformedFrameLog(pos, ex.Message, preview, LogWireFramePayloads));
                    // Don't kill the session on a single malformed frame — match C++ side
                    // behavior (pipe_client.cpp:191 also silently skips). Loop back to
                    // read the next frame.
                    continue;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
