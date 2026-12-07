using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using FluentFTP.Exceptions;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Interface the TransferWorker uses to signal the enclosing IpcSession that
/// a transport fault was detected. Session implementations (IpcSession) own
/// the reconnect orchestration. Kept as an interface so tests can construct
/// a worker without a full session.
/// </summary>
internal interface IIpcSessionSupervisor
{
    void SignalTransportFault(Exception ex);
}

/// <summary>
/// Owns one <see cref="ITransferClient"/> for one IPC session and drives all
/// file operations for it.
///
/// Protocol-agnostic — the same worker handles SFTP (Renci), FTP (FluentFTP),
/// and anything else we add later, because <see cref="ITransferClient"/> hides
/// the backend.
///
/// Threading model: three tasks (SFTP) or two (FTP).
///
/// 1. <see cref="RouterLoopAsync"/> drains <see cref="IpcPipeHost.Inbound"/>.
///    For each frame it peeks the <c>"msg"</c> field. Out-of-band frames
///    (<c>file_exists_reply</c>, <c>cancel</c>, <c>session_ack</c>, plus the
///    legacy receive-only <c>queue_pause</c>/<c>queue_resume</c> advisories)
///    dispatch synchronously on the router thread. Everything else is
///    classified into control or transfer and forwarded to the matching channel.
///
/// 2. Control loop — drains <see cref="_controlChannel"/>, handles
///    list/mkdir/rmdir/delete/rename/chmod. Runs serially against the client.
///
/// 3. Transfer loop (SFTP only) — drains <see cref="_transferChannel"/>,
///    handles upload/download. Runs concurrently with the control loop on
///    the SAME SftpClient. Renci multiplexes SFTP requests on one channel
///    (dict keyed by wire request id, per-packet wire lock, per-request
///    AutoResetEvent — verified in Renci 2025.1.0 source), so an in-flight
///    upload's WRITE chunks interleave safely with a control op's OPENDIR.
///
/// For FTP: the transfer channel is never written to; upload/download frames
/// route to <see cref="_controlChannel"/> and serialize against control ops.
/// FTP's text control channel is stateful (CWD/PWD/TYPE) and not multiplexable,
/// so interleaving WOULD corrupt the wire.
///
/// Both loops are allowed to block inside <see cref="AskFileExists"/> waiting
/// for a <c>file_exists_reply</c>, because the router keeps draining the pipe
/// and delivers the reply through <see cref="OnFileExistsReply"/>.
/// </summary>
internal sealed class TransferWorker : IpcInboundVisitor, IAsyncDisposable
{
    private const string OversizedListError =
        "Directory listing is too large to send (exceeds the 64 MiB IPC frame limit).";
    private readonly IIpcPipeHost _host;
    private readonly ITransferClient _client;
    private readonly string _sessionId;
    private readonly string _logTag;
    private readonly CancellationTokenSource _workerCts;

    // Set by RequestReconnect() BEFORE cancelling _workerCts so op-handler OCE
    // catches can distinguish reconnect-driven cancellation from user cancel.
    // volatile so reads/writes across worker + supervisor threads don't need a lock.
    // internal (not private) so IpcSessionSupervisorDeadlockTests can read it
    // directly to verify RequestReconnect() set the field on the worker itself,
    // rather than relying on a harness-side bookkeeping flag that proves nothing.
    internal volatile bool _reconnectRequested;

    // Supervisor reference, set by IpcSession in Task 5. Null-tolerant: if null
    // (e.g. in Task 4's CancellationAttributionTests that don't construct a
    // session), the worker logs and continues — tests observe state via
    // RoutedCancellationError directly without needing a supervisor.
    internal IIpcSessionSupervisor? _supervisor;

    // Test seam — incremented at every IpcInboundReader.Dispatch call site
    // (router OOB path + drain-loop path). TransferWorkerSessionScopingTests
    // observe this counter to assert that frames with mismatched session_id
    // were dropped before dispatch (counter does NOT tick) vs frames that
    // passed the filter and reached the visitor (counter ticks).
    // Mutated via Interlocked.Increment from the router AND drain loops (which
    // run on different threads), so plain ++ would race even on a volatile int —
    // ++ is a non-atomic read-modify-write and updates can be lost. Interlocked
    // is the correct primitive; volatile is dropped because Interlocked already
    // provides a full memory fence so subsequent plain reads observe the update.
    internal int _dispatchedFrameCount;

    private readonly ConcurrentDictionary<int, CancellationTokenSource> _inFlight = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<FileExistsReplyFrame>> _pendingFileExists = new();
    // Cancels that arrived before the op was picked up from _controlChannel /
    // _transferChannel (StartOp hadn't been called yet, so there was no CTS in
    // _inFlight). When StartOp creates the CTS, it checks this set and immediately
    // cancels if pre-cancelled. Without this, cancels for queued ops are silently
    // lost and the op blocks forever on file_exists_reply that will never come.
    private readonly ConcurrentDictionary<int, byte> _preCancelledIds = new();
    /// <summary>
    /// Control ops (list/mkdir/rmdir/delete/rename/chmod) awaiting serial execution.
    /// Unbounded to avoid back-pressuring the router while a loop is blocked in
    /// <see cref="AskFileExists"/>.
    /// </summary>
    private readonly Channel<JsonDocument> _controlChannel = Channel.CreateUnbounded<JsonDocument>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    /// <summary>
    /// Transfer ops (upload/download) awaiting serial execution by the transfer
    /// loop. Only written when the client is SFTP; for FTP all ops go to
    /// <see cref="_controlChannel"/> instead.
    /// </summary>
    private readonly Channel<JsonDocument> _transferChannel = Channel.CreateUnbounded<JsonDocument>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    // True when the client supports concurrent ops on one session (SFTP). False
    // for FTP where control and transfers must serialize. Set in the ctor so
    // the router can classify every frame with one cheap check.
    private readonly bool _splitEnabled;

    private Task? _routerTask;
    private Task? _controlTask;
    private Task? _transferTask;
    private int _disposed;

    public TransferWorker(
        IIpcPipeHost host,
        ITransferClient client,
        string sessionId,
        string logTag,
        CancellationToken parentToken)
    {
        _host = host;
        _client = client;
        _sessionId = sessionId;
        _logTag = logTag;
        _workerCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        // SFTP path multiplexes safely (Renci keys by wire request id, locks
        // the send only per-packet). FTP path must stay serial — its text
        // control channel is stateful and concurrent commands corrupt state.
        _splitEnabled = client is SftpTransferClient;
    }

    public bool IsRunning => _controlTask is { IsCompleted: false }
                          && _routerTask is { IsCompleted: false }
                          && (!_splitEnabled || _transferTask is { IsCompleted: false })
                          && _client.IsConnected;

    public void Start()
    {
        if (_controlTask is not null || _routerTask is not null)
            throw new InvalidOperationException("TransferWorker already started.");
        _controlTask = Task.Run(() => DrainLoopAsync(_controlChannel.Reader, "control"));
        // Only spawn the transfer loop when the client supports concurrent ops.
        // For FTP, the router funnels everything into _controlChannel and this
        // task stays null (IsRunning and Dispose both check _splitEnabled).
        if (_splitEnabled)
            _transferTask = Task.Run(() => DrainLoopAsync(_transferChannel.Reader, "transfer"));
        _routerTask = Task.Run(RouterLoopAsync);
    }

    // -----------------------------------------------------------------------
    // Router loop — drains the pipe inbound channel, dispatches out-of-band
    // frames immediately, classifies op frames into _controlChannel or
    // _transferChannel.
    // -----------------------------------------------------------------------

    private async Task RouterLoopAsync()
    {
        var ct = _workerCts.Token;
        try
        {
            await foreach (var doc in _host.Inbound.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var msgType = PeekMsg(doc);
                NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc",
                    FormatReceivedFrameLog(msgType, doc, IpcPipeHost.LogWireFramePayloads));

                // Filter inbound frames by session_id. After a supervisor-driven reconnect
                // the new worker reads the same _host.Inbound channel as the old worker;
                // frames queued before the swap (transfer_done, result, list_result, etc.)
                // can still be sitting in the channel and would otherwise be dispatched
                // against the fresh _sessionId's handlers — corrupting the new session's
                // pending state. Drop frames whose session_id is non-empty AND differs
                // from this worker's captured _sessionId.
                //
                // 2026-04-26: empty-string session_id MUST pass through. The fzconnector
                // C++ side emits some op frames (notably `upload`) with `session_id: ""`
                // — the field is serialized but populated only on frames where the C++
                // side has the live id in scope. Treating empty as "explicitly mismatched"
                // silently drops every upload, which surfaced as "stuck at starting upload"
                // in the fzconnector window. The router is per-pipe and only one worker
                // owns a pipe at a time (the supervisor disposes the old worker before
                // the new one starts), so a frame with no specified session_id can only
                // belong to the current worker.
                //
                // The check sits BEFORE the IsOutOfBand branch so file_exists_reply (and
                // every other OOB control frame) is filtered the same way as
                // channel-routed op frames.
                var frameSessionId = PeekSessionId(doc);
                if (!string.IsNullOrEmpty(frameSessionId) && frameSessionId != _sessionId)
                {
                    NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc.router.session_mismatch",
                        $"dropped stale frame msg='{msgType}' frame_session='{frameSessionId}' worker_session='{_sessionId}'");
                    doc.Dispose();
                    continue;
                }

                if (IsOutOfBand(msgType))
                {
                    try
                    {
                        // Bump the dispatch counter BEFORE the call so tests observe it
                        // even if the visitor handler throws — the contract is "frame
                        // reached dispatch", not "frame handled successfully".
                        // Interlocked because the drain loop also increments this counter
                        // from another thread; ++ would race and drop updates.
                        Interlocked.Increment(ref _dispatchedFrameCount);
                        IpcInboundReader.Dispatch(doc, this);
                    }
                    catch (Exception ex)
                    {
                        NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc", $"OOB dispatch failed", ex);
                    }
                    finally
                    {
                        doc.Dispose();
                    }
                }
                else
                {
                    // Route to transfer channel only when split is enabled AND
                    // the op is a transfer. Everything else — control ops and
                    // any unknown message type — goes to control with a warning
                    // so future protocol additions don't silently land on the
                    // wrong worker.
                    var writer = ClassifyChannel(msgType);
                    if (!writer.TryWrite(doc))
                    {
                        doc.Dispose();
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc", $"router loop crashed", ex);
        }
        finally
        {
            _controlChannel.Writer.TryComplete();
            _transferChannel.Writer.TryComplete();
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"router loop exited");
        }
    }

    internal static string FormatReceivedFrameLog(string? msgType, JsonDocument doc, bool includePayload)
    {
        var message = $"router: received frame msg='{msgType}'";
        if (!includePayload) return message;

        var rawPreview = doc.RootElement.GetRawText();
        if (rawPreview.Length > 500) rawPreview = rawPreview.Substring(0, 500) + "...";
        return $"{message} raw={rawPreview}";
    }

    /// <summary>
    /// Pick the outgoing channel for a non-OOB frame. Transfer ops (upload/
    /// download) go to the transfer channel when split is enabled; everything
    /// else (including unknown msg types) goes to control with a warn log so
    /// protocol drift surfaces instead of silently serializing in the wrong
    /// place.
    /// </summary>
    private ChannelWriter<JsonDocument> ClassifyChannel(string? msgType)
    {
        if (_splitEnabled && IsTransferOp(msgType))
            return _transferChannel.Writer;
        if (!IsKnownControlOp(msgType))
            NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"router: unknown msg '{msgType}', defaulting to control channel");
        return _controlChannel.Writer;
    }

    private static bool IsTransferOp(string? msgType) => msgType is
        IpcMsg.Upload or
        IpcMsg.Download;

    private static bool IsKnownControlOp(string? msgType) => msgType is
        IpcMsg.List or
        IpcMsg.Mkdir or
        IpcMsg.Rmdir or
        IpcMsg.Delete or
        IpcMsg.Rename or
        IpcMsg.Chmod;

    // -----------------------------------------------------------------------
    // Drain loop — parameterized body shared by the control and transfer
    // workers. Each reads one channel and dispatches serially against the
    // shared visitor. Safe to block inside AskFileExists on either loop
    // because the router keeps draining the pipe from a third task.
    //
    // Final cleanup (cancelling in-flight CTSes, waking pending file_exists)
    // happens in DisposeAsync after BOTH loops have exited, so a slower loop
    // doesn't get its state yanked by the faster one's finally block.
    // -----------------------------------------------------------------------

    private async Task DrainLoopAsync(ChannelReader<JsonDocument> reader, string loopName)
    {
        var ct = _workerCts.Token;
        try
        {
            await foreach (var doc in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var opMsgType = PeekMsg(doc);
                NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{loopName}: processing frame msg='{opMsgType}'");
                try
                {
                    // Mirrors the router OOB path — counter ticks at each dispatch site
                    // so the test seam covers BOTH paths (channel-routed control/transfer
                    // ops AND router-dispatched OOB frames). Interlocked because the
                    // router OOB path also increments from a different thread.
                    Interlocked.Increment(ref _dispatchedFrameCount);
                    IpcInboundReader.Dispatch(doc, this);
                }
                catch (Exception ex)
                {
                    NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc", $"{loopName} dispatch failed", ex);
                }
                finally
                {
                    doc.Dispose();
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc", $"{loopName} loop crashed", ex);
        }
        finally
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{loopName} loop exited");
        }
    }

    private static string? PeekMsg(JsonDocument doc)
    {
        if (doc.RootElement.TryGetProperty("msg", out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    // Peek "session_id" off the raw JSON without deserializing the whole frame.
    // Returns null when the field is absent OR present but not a JSON string
    // (the wire format always sends string ids, but treat anything else as
    // "no session id" and let the frame through — same defensive posture as
    // PeekMsg). The router uses this to drop stale frames after reconnect;
    // see the comment block in RouterLoopAsync.
    private static string? PeekSessionId(JsonDocument doc)
    {
        if (doc.RootElement.TryGetProperty("session_id", out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    private static bool IsOutOfBand(string? msgType) => msgType is
        IpcMsg.FileExistsReply or
        IpcMsg.Cancel or
        IpcMsg.QueuePause or
        IpcMsg.QueueResume or
        IpcMsg.SessionAck;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _workerCts.Cancel(); } catch { }
        _controlChannel.Writer.TryComplete();
        _transferChannel.Writer.TryComplete();

        // A transfer library can be parked in a synchronous socket read that does
        // not observe _workerCts promptly. Close the owned client before joining the
        // drain loops so its socket/channel teardown unblocks that call. Waiting
        // first creates an ownership deadlock: DisposeAsync waits for the handler,
        // while the handler waits for the client that DisposeAsync has not closed.
        // Both production clients make Dispose idempotent, and this is teardown-only
        // (reconnect waits for the old worker to exit before disposing it).
        try { _client.Dispose(); } catch { }

        var tasks = new[] { _routerTask, _controlTask, _transferTask }
            .Where(t => t is not null).Cast<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
        }

        // Both loops have exited — safe to cancel any in-flight op CTSes and
        // wake anything still parked in AskFileExists. Doing this before the
        // loops exit would race their own finally blocks.
        foreach (var kv in _inFlight)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        foreach (var kv in _pendingFileExists)
        {
            kv.Value.TrySetCanceled();
        }
        _inFlight.Clear();
        _pendingFileExists.Clear();
        _preCancelledIds.Clear();

        // Drain any frames the router accepted but the loops never ran so we
        // return their pooled JsonDocument buffers.
        while (_controlChannel.Reader.TryRead(out var stale)) stale.Dispose();
        while (_transferChannel.Reader.TryRead(out var stale)) stale.Dispose();

        try { _workerCts.Dispose(); } catch { }
    }

    // -----------------------------------------------------------------------
    // Out-of-band frames
    // -----------------------------------------------------------------------

    public override void OnCancel(CancelFrame frame)
    {
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"OnCancel: id={frame.Id}");
        // Cancel the per-op CTS but do NOT remove it from _inFlight or dispose it.
        // The op thread is still inside the Renci/FluentFTP call using the token from
        // this CTS. EndOp (in the handler's finally block) handles removal + disposal
        // after the op actually exits, which is the correct lifecycle.
        if (_inFlight.TryGetValue(frame.Id, out var cts))
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"OnCancel: cancelling CTS for id={frame.Id}");
            try
            {
                cts.Cancel();
                NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"OnCancel: CTS.Cancel() returned for id={frame.Id}");
            }
            catch (Exception ex)
            {
                NetLog.Error(NetLogCategory.Ipc, _logTag, "ipc", $"OnCancel: CTS.Cancel() threw for id={frame.Id}: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }
        else
        {
            // Op hasn't been picked up from _controlChannel / _transferChannel
            // yet — store the id so StartOp can immediately cancel the CTS
            // when the op starts.
            _preCancelledIds[frame.Id] = 0;
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"OnCancel: id={frame.Id} not in _inFlight, stored as pre-cancelled");
        }
        if (_pendingFileExists.TryRemove(frame.Id, out var tcs))
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"OnCancel: id={frame.Id} cancelled pending file_exists");
            tcs.TrySetCanceled();
        }
    }

    public override void OnFileExistsReply(FileExistsReplyFrame frame)
    {
        if (_pendingFileExists.TryRemove(frame.Id, out var tcs))
        {
            tcs.TrySetResult(frame);
        }
    }

    public override void OnQueuePause(QueuePauseFrame frame) { /* advisory */ }
    public override void OnQueueResume(QueueResumeFrame frame) { /* advisory */ }
    public override void OnSessionAck(SessionAckFrame frame) { /* informational */ }
    public override void OnUnknown(string msgType, JsonDocument document)
    {
        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"unknown frame '{msgType}', dropping");
    }

    // -----------------------------------------------------------------------
    // Operations
    // -----------------------------------------------------------------------

    public override void OnList(ListFrame frame)
    {
        NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"OnList: path='{frame.Path}' id={frame.Id}");
        var ct = StartOp(frame.Id);
        try
        {
            var info = _client.ListDirectory(frame.Path, ct);
            var entries = new ListEntry[info.Count];
            for (int i = 0; i < info.Count; i++)
            {
                var f = info[i];
                entries[i] = new ListEntry(
                    Name: f.Name,
                    Size: f.Size,
                    Dir: f.IsDirectory,
                    Modified: f.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    Perms: f.PermissionsText,
                    Owner: f.Owner);
            }
            var sendStatus = _host.SendBlockingWithStatus(
                new ListResultFrame(frame.Id, true, null, frame.Path, entries),
                ct);
            if (sendStatus == IpcSendStatus.FrameTooLarge)
            {
                // FZ has no request timeout. A bare rejection would leave its
                // list operation pending forever, so complete the same request
                // with a small failure frame. The failure path ignores path and
                // entries; keep both empty so a hostile near-limit input path
                // cannot make the fallback oversized too.
                _host.SendBlocking(
                    new ListResultFrame(
                        frame.Id,
                        false,
                        OversizedListError,
                        string.Empty,
                        Array.Empty<ListEntry>()),
                    CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"list id={frame.Id} cancelled (OCE)");
            _host.SendBlocking(new ListResultFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested), frame.Path, Array.Empty<ListEntry>()),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during OnList: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new ListResultFrame(frame.Id, false,
                    "Connection lost - retrying", frame.Path, Array.Empty<ListEntry>()),
                    CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"list id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new ListResultFrame(frame.Id, false, ex.Message, frame.Path, Array.Empty<ListEntry>()),
                CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnDownload(DownloadFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            var stat = _client.GetFileInfo(frame.RemotePath, ct);
            if (stat is null)
            {
                _host.SendBlocking(new TransferDoneFrame(frame.Id, false, "Remote file not found"), ct);
                return;
            }

            long remoteSize = stat.Value.Size;
            string targetPath = frame.LocalPath;
            FileMode mode = FileMode.Create;
            long resumeFrom = 0;

            if (File.Exists(targetPath))
            {
                var fi = new FileInfo(targetPath);
                var reply = AskFileExists(
                    id: frame.Id,
                    download: true,
                    localPath: targetPath,
                    localSize: fi.Length,
                    localTime: fi.LastWriteTimeUtc,
                    remoteName: Path.GetFileName(frame.RemotePath),
                    remoteSize: remoteSize,
                    remoteTime: stat.Value.LastWriteUtc,
                    canResume: true,
                    ct: ct);

                NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"file_exists reply action='{reply.Action}' new_name='{reply.NewName ?? "<null>"}'");

                if (reply.Action == IpcFileExistsAction.Rename)
                {
                    if (string.IsNullOrWhiteSpace(reply.NewName))
                    {
                        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"rename requested but new_name missing — aborting transfer");
                        _host.SendBlocking(new TransferDoneFrame(frame.Id, false, "Rename requested but no new name supplied"), ct);
                        return;
                    }
                    if (!IsValidRenameFileName(reply.NewName))
                    {
                        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", "rename requested with an invalid file name — aborting transfer");
                        _host.SendBlocking(new TransferDoneFrame(frame.Id, false, "Rename requested with an invalid file name"), ct);
                        return;
                    }
                    var dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
                    targetPath = Path.Combine(dir, reply.NewName);
                    NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"download rename -> '{targetPath}'");
                    if (File.Exists(targetPath))
                    {
                        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"rename target already exists at '{targetPath}'");
                        _host.SendBlocking(new TransferDoneFrame(frame.Id, false, $"Rename target '{reply.NewName}' already exists"), ct);
                        return;
                    }
                    mode = FileMode.Create;
                    resumeFrom = 0;
                }
                else if (!ResolveDownloadAction(reply.Action, fi, stat.Value, out mode, out resumeFrom))
                {
                    _host.SendBlocking(new TransferDoneFrame(frame.Id, true, null), ct);
                    return;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var fs = new FileStream(targetPath, mode, FileAccess.Write, FileShare.Read);
            // Seek the local stream to the resume offset before handing it to
            // the client. SFTP has a resume fast-path that reads from the
            // remote at the same offset; FTP's FluentFTP backend uses REST to
            // tell the server to start at resumeFrom. Both backends expect
            // the local stream to already be positioned.
            if (resumeFrom > 0) fs.Seek(resumeFrom, SeekOrigin.Begin);

            var lastReport = 0L;
            var progressCount = 0;
            _client.DownloadFile(frame.RemotePath, fs, resumeFrom, bytes =>
            {
                var b = bytes + resumeFrom;
                if (b - lastReport >= 65536 || b == remoteSize)
                {
                    lastReport = b;
                    progressCount++;
                    var sent = _host.Send(new TransferProgressFrame(frame.Id, b, remoteSize));
                    if (!sent && progressCount <= 3)
                        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"download id={frame.Id} progress Send returned false (channel full?)");
                }
            }, ct);

            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"download id={frame.Id} complete, {progressCount} progress frames sent, lastReport={lastReport}");
            _host.SendBlocking(new TransferDoneFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{nameof(OnDownload)} id={frame.Id} cancelled (OCE)");
            _host.SendBlocking(new TransferDoneFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnDownload)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new TransferDoneFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{nameof(OnDownload)} id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new TransferDoneFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnUpload(UploadFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            if (!File.Exists(frame.LocalPath))
            {
                _host.SendBlocking(new TransferDoneFrame(frame.Id, false, "Local file not found"), ct);
                return;
            }

            var fi = new FileInfo(frame.LocalPath);
            bool canOverride = true;
            long resumeFrom = 0;
            string remotePath = frame.RemotePath;

            var stat = _client.GetFileInfo(remotePath, ct);
            if (stat is not null)
            {
                var reply = AskFileExists(
                    id: frame.Id,
                    download: false,
                    localPath: frame.LocalPath,
                    localSize: fi.Length,
                    localTime: fi.LastWriteTimeUtc,
                    remoteName: Path.GetFileName(remotePath),
                    remoteSize: stat.Value.Size,
                    remoteTime: stat.Value.LastWriteUtc,
                    canResume: true,
                    ct: ct);

                if (reply.Action == IpcFileExistsAction.Rename)
                {
                    if (string.IsNullOrWhiteSpace(reply.NewName))
                    {
                        _host.SendBlocking(new TransferDoneFrame(frame.Id, false, "Rename requested but no new name supplied"), ct);
                        return;
                    }
                    if (!IsValidRemotePathComponent(reply.NewName))
                    {
                        _host.SendBlocking(new TransferDoneFrame(frame.Id, false,
                            "Rename requested with an invalid file name"), ct);
                        return;
                    }
                    var slash = remotePath.LastIndexOf('/');
                    var remoteDir = slash >= 0 ? remotePath.Substring(0, slash) : string.Empty;
                    remotePath = string.IsNullOrEmpty(remoteDir) ? reply.NewName : $"{remoteDir}/{reply.NewName}";
                    canOverride = false;
                }
                else if (!ResolveUploadAction(reply.Action, fi, stat.Value, out canOverride, out resumeFrom))
                {
                    _host.SendBlocking(new TransferDoneFrame(frame.Id, true, null), ct);
                    return;
                }
            }

            // Ensure the remote parent directory exists before uploading. If
            // we created any segments FZ never asked for, signal it so the
            // pane re-lists — otherwise new directories stay invisible until
            // the user navigates away and back. FZ debounces + walks ancestors
            // on its side, so we just emit the deepest parent and move on.
            var lastSlash = remotePath.LastIndexOf('/');
            if (lastSlash > 0)
            {
                var parentDir = remotePath.Substring(0, lastSlash);
                _client.EnsureDirectory(parentDir);
                _host.SendBlocking(new RemoteStateChangedFrame(_sessionId, parentDir), ct);
            }

            using var fs = new FileStream(frame.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (resumeFrom > 0) fs.Seek(resumeFrom, SeekOrigin.Begin);

            var lastReport = 0L;
            var progressCount = 0;
            _client.UploadFile(fs, remotePath, canOverride, resumeFrom, bytes =>
            {
                if (bytes - lastReport >= 65536 || bytes == fi.Length)
                {
                    lastReport = bytes;
                    progressCount++;
                    var sent = _host.Send(new TransferProgressFrame(frame.Id, bytes, fi.Length));
                    if (!sent && progressCount <= 3)
                        NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc", $"upload id={frame.Id} progress Send returned false (channel full?)");
                }
            }, ct);

            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"upload id={frame.Id} complete, {progressCount} progress frames sent, lastReport={lastReport}");
            _host.SendBlocking(new TransferDoneFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{nameof(OnUpload)} id={frame.Id} cancelled (OCE)");
            _host.SendBlocking(new TransferDoneFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnUpload)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new TransferDoneFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"{nameof(OnUpload)} id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new TransferDoneFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnDelete(DeleteFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < frame.Files.Count; i++)
            {
                if (IsValidRemotePathComponent(frame.Files[i])) continue;
                _host.SendBlocking(new ResultFrame(frame.Id, false, "Invalid remote name"), ct);
                return;
            }

            foreach (var name in frame.Files)
            {
                ct.ThrowIfCancellationRequested();
                _client.DeleteFile(JoinPath(frame.Path, name));
            }
            _host.SendBlocking(new ResultFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            _host.SendBlocking(new ResultFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                // Do NOT auto-retry mutating ops — the mutation may have already
                // applied server-side. Signal the supervisor so it can reconnect;
                // FZ and/or the user will re-issue the op if needed.
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnDelete)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new ResultFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"delete id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new ResultFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnRmdir(RmdirFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidRemotePathComponent(frame.Dir))
            {
                _host.SendBlocking(new ResultFrame(frame.Id, false, "Invalid remote name"), ct);
                return;
            }
            _client.DeleteDirectory(JoinPath(frame.Path, frame.Dir));
            _host.SendBlocking(new ResultFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            _host.SendBlocking(new ResultFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                // Mutating ops are not replayed after reconnect — see OnDelete.
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnRmdir)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new ResultFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"rmdir id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new ResultFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnMkdir(MkdirFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            ct.ThrowIfCancellationRequested();
            _client.CreateDirectory(frame.Path);
            _host.SendBlocking(new ResultFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            _host.SendBlocking(new ResultFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                // Mutating ops are not replayed after reconnect — see OnDelete.
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnMkdir)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new ResultFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"mkdir id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new ResultFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnRename(RenameFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidRemotePathComponent(frame.FromName)
                || !IsValidRemotePathComponent(frame.ToName))
            {
                _host.SendBlocking(new ResultFrame(frame.Id, false, "Invalid remote name"), ct);
                return;
            }
            var fromFull = JoinPath(frame.FromPath, frame.FromName);
            var toFull   = JoinPath(frame.ToPath,   frame.ToName);
            _client.Rename(fromFull, toFull);
            _host.SendBlocking(new ResultFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            _host.SendBlocking(new ResultFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                // Mutating ops are not replayed after reconnect — see OnDelete.
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnRename)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new ResultFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"rename id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new ResultFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    public override void OnChmod(ChmodFrame frame)
    {
        var ct = StartOp(frame.Id);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidRemotePathComponent(frame.File))
            {
                _host.SendBlocking(new ResultFrame(frame.Id, false, "Invalid remote name"), ct);
                return;
            }
            var full = JoinPath(frame.Path, frame.File);
            // 2026-06-02: parse octal perms defensively. Convert.ToInt16 throws
            // FormatException/OverflowException on a malformed Perms string from
            // the child; surface a clear error instead of an opaque op failure.
            short octal;
            try
            {
                var trimmed = frame.Perms.TrimStart('0');
                if (trimmed.Length == 0) trimmed = "0";
                octal = Convert.ToInt16(trimmed, 8);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                _host.SendBlocking(new ResultFrame(frame.Id, false,
                    $"Invalid permissions '{frame.Perms}'"), ct);
                return;
            }
            _client.ChangePermissions(full, octal);
            _host.SendBlocking(new ResultFrame(frame.Id, true, null), ct);
        }
        catch (OperationCanceledException)
        {
            _host.SendBlocking(new ResultFrame(frame.Id, false,
                RoutedCancellationError(_reconnectRequested)), CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (IsTransportFailure(ex))
            {
                // Mutating ops are not replayed after reconnect — see OnDelete.
                NetLog.Warn(NetLogCategory.Ipc, _logTag, "ipc.transport_fault",
                    $"Transport failure during {nameof(OnChmod)}: {ex.GetType().Name}: {ex.Message}");
                _host.SendBlocking(new ResultFrame(frame.Id, false,
                    "Connection lost - retrying"), CancellationToken.None);
                RequestReconnect();
                _supervisor?.SignalTransportFault(ex);
                return;
            }
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"chmod id={frame.Id} failed: {ex.GetType().Name}: {ex.Message}");
            _host.SendBlocking(new ResultFrame(frame.Id, false, ex.Message), CancellationToken.None);
        }
        finally { EndOp(frame.Id); }
    }

    // -----------------------------------------------------------------------
    // Reconnect API — called by IpcSession supervisor (Task 5) or triggered
    // internally when an op handler detects a transport failure.
    // -----------------------------------------------------------------------

    // Routing helper exposed as internal static for unit tests. Op-handler
    // OCE catch branches call this to decide the error string sent back to FZ.
    // false → user-driven cancel (FZ removes op from queue).
    // true  → reconnect-driven cancel (FZ keeps op in queue for resume).
    internal static string RoutedCancellationError(bool reconnectRequested) =>
        reconnectRequested ? "Connection lost - retrying" : "Cancelled";

    /// <summary>
    /// Cancels the worker's drain loops without disposing the client. The
    /// supervisor (IpcSession) owns client disposal because it's about to
    /// replace the client with a freshly-constructed one.
    ///
    /// Sets _reconnectRequested BEFORE cancelling so op-handler OCE branches
    /// can route the TransferDoneFrame error string correctly.
    /// </summary>
    public void RequestReconnect()
    {
        _reconnectRequested = true;
        try { _workerCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Awaits the three drain-loop tasks. Does NOT dispose anything — caller
    /// (the supervisor) orchestrates disposal after this returns.
    /// </summary>
    public async Task WaitForExitAsync(CancellationToken ct)
    {
        var tasks = new System.Collections.Generic.List<Task>(3);
        if (_controlTask is not null) tasks.Add(_controlTask);
        if (_transferTask is not null) tasks.Add(_transferTask);
        if (_routerTask is not null) tasks.Add(_routerTask);
        if (tasks.Count == 0) return;
        await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Transport-failure exception classifier. Returns true when the supervisor
    /// pattern should engage (RequestReconnect + SignalTransportFault); false
    /// when the failure is op-level / user-correctable and should surface to FZ
    /// as an ordinary error.
    /// Visibility is internal so unit tests can exercise branches directly.
    /// </summary>
    internal static bool IsTransportFailure(Exception ex)
    {
        // Top-level explicit exclusions FIRST. These classes are NEVER transport
        // regardless of what they wrap, because the wrapping is an artifact of
        // the library's internal layering rather than a transport drop. Running
        // these checks before the walker makes the invariant explicit in code:
        // a wrong-creds error will return false even if (in some future library
        // version) it carries a SocketException somewhere in its inner chain.
        // Without this ordering, a future FluentFTP could regress users into a
        // tight reconnect loop on bad creds (the supervisor would churn the FTP-
        // ALG endpoint instead of surfacing the auth failure for the user to
        // fix). Same defensive logic for Renci: auth failures and Sftp op errors
        // are application-level, never transport.

        // FluentFTP server-protocol / app-level exceptions — never transport.
        //   - FtpAuthenticationException: 530 / bad creds. User fix required.
        //   - FtpCommandException: any non-OK reply code (4xx/5xx, including 550
        //     file-not-found). FtpAuthenticationException inherits this so the
        //     auth check above is technically redundant — kept for clarity and
        //     to make intent explicit if the inheritance changes upstream.
        //   - FtpMissingObjectException: 550-style "no such file/dir". App-level.
        //   - FtpHashUnsupportedException / FtpProtocolUnsupportedException /
        //     FtpListParseException / FtpSecurityNotAvailableException: protocol-
        //     capability mismatches. Not transport drops.
        //   - FtpInvalidCertificateException: TLS cert rejected by the user /
        //     callback. Reconnecting with the same cert would loop.
        //   - FtpProxyException: proxy refused / misconfigured. User fix.
        if (ex is FtpAuthenticationException) return false;
        if (ex is FtpCommandException) return false;
        if (ex is FtpMissingObjectException) return false;
        if (ex is FtpHashUnsupportedException) return false;
        if (ex is FtpProtocolUnsupportedException) return false;
        if (ex is FtpListParseException) return false;
        if (ex is FtpSecurityNotAvailableException) return false;
        if (ex is FtpInvalidCertificateException) return false;
        if (ex is FtpProxyException) return false;

        // Renci SSH exclusions — auth failure and op-level Sftp errors are not
        // transport. Note: the SshException catch-all later will not match these
        // anyway because they're checked here, but the explicit exclusion makes
        // the intent obvious to a future reader and is robust against a library
        // version that ever populates a transport-class inner on these types.
        if (ex is Renci.SshNet.Common.SshAuthenticationException) return false;
        if (ex is Renci.SshNet.Common.SftpException) return false;

        // Walk the inner-exception chain. Any link being a transport-class
        // exception classifies the whole thing as a transport drop. This handles
        // arbitrary wrapping by FluentFTP (FtpException -> IOException -> SocketException),
        // Renci (SshException -> SocketException), and .NET's pipe/socket layer
        // (IOException -> SocketException) with one walker rather than a fragile
        // ladder of `is X xEx && xEx.InnerException is Y` checks. .InnerException
        // is set once via constructor and the runtime does not produce cyclic
        // chains, so the loop terminates when InnerException is null.
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            // TCP-level drop. Any wrap depth.
            if (e is System.Net.Sockets.SocketException) return true;
            // SSH channel timed out. Renci can place this at depth 0 or wrap it.
            if (e is Renci.SshNet.Common.SshOperationTimeoutException) return true;
            // Read/write timeout from any source — FluentFTP data-channel timeouts,
            // pipe timeouts, .NET stream timeouts. Treat as transport at any depth.
            if (e is TimeoutException) return true;
            // Client already disposed mid-op — happens during reconnect-driven
            // teardown races and during normal disposal of a stale session.
            if (e is ObjectDisposedException) return true;
        }

        // Top-level catch-alls AFTER the walker — only matched if the walker
        // didn't classify and the exclusions above didn't fire.
        //
        // Bare SshException covers Renci's "Channel was closed" path with no
        // socket-class inner. SshConnectionException inherits SshException and
        // is neither excluded class above, so it's subsumed here.
        if (ex is Renci.SshNet.Common.SshException) return true;

        // Bare FtpException covers FluentFTP's top-level "Disconnected" /
        // "Connection lost" path when the underlying socket gives up without a
        // recognisable inner. Anything that wrapped a SocketException at any
        // depth was already classified true by the walker above, so this branch
        // only fires for FluentFTP-thrown bare FtpExceptions whose inners are
        // non-transport (or null).
        if (ex is FtpException) return true;

        return false;
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static string JoinPath(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return name;
        if (dir.EndsWith('/')) return dir + name;
        return dir + "/" + name;
    }

    private CancellationToken StartOp(int id)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_workerCts.Token);
        _inFlight[id] = cts;
        // If a cancel arrived while this op was still queued in the control
        // or transfer channel, the id was stored in _preCancelledIds. Cancel
        // the CTS immediately so the op throws OCE before doing any work
        // (especially before blocking on file_exists_reply).
        if (_preCancelledIds.TryRemove(id, out _))
        {
            NetLog.Info(NetLogCategory.Ipc, _logTag, "ipc", $"StartOp: id={id} was pre-cancelled, cancelling immediately");
            try { cts.Cancel(); } catch { }
        }
        return cts.Token;
    }

    private void EndOp(int id)
    {
        if (_inFlight.TryRemove(id, out var cts))
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private (string Action, string? NewName) AskFileExists(
        int id, bool download,
        string localPath, long localSize, DateTime localTime,
        string remoteName, long remoteSize, DateTime remoteTime,
        bool canResume,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<FileExistsReplyFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFileExists[id] = tcs;
        using var reg = ct.Register(() => tcs.TrySetCanceled());

        // FileExistsFrame is a control frame FZ needs to receive — use SendBlocking
        // so we don't silently drop it when the outbound channel is full.
        _host.SendBlocking(new FileExistsFrame(
            Id: id,
            SessionId: _sessionId,
            Download: download,
            LocalPath: localPath,
            LocalSize: localSize,
            LocalTime: localTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            RemoteName: remoteName,
            RemoteSize: remoteSize,
            RemoteTime: remoteTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            CanResume: canResume), ct);

        // Defensive 60s timeout — if FZ never sends file_exists_reply (should be
        // impossible since FZ always sends cancel on queue pause per protocol,
        // but belt-and-braces), we time out rather than block the op thread forever.
        // The per-op CTS (ct) is also a valid cancellation path.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using var timeoutReg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());

        var reply = tcs.Task.GetAwaiter().GetResult();
        return (reply.Action ?? IpcFileExistsAction.Skip, reply.NewName);
    }

    private static bool IsValidRenameFileName(string name)
    {
        if (name is "." or ".." || Path.IsPathRooted(name)) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);
    }

    // FileZilla sends mutation parents and leaf names as separate fields.
    // Reject both separator forms: FluentFTP normalizes '\\' to '/' before
    // issuing commands, so either one could otherwise escape the supplied parent.
    private static bool IsValidRemotePathComponent(string name) =>
        !string.IsNullOrEmpty(name)
        && name is not "." and not ".."
        && name.IndexOf('/') < 0
        && name.IndexOf('\\') < 0
        && name.IndexOf('\0') < 0;

    private static bool ResolveDownloadAction(
        string action,
        FileInfo localFi,
        (long Size, DateTime LastWriteUtc) remote,
        out FileMode mode,
        out long resumeFrom)
    {
        mode = FileMode.Create;
        resumeFrom = 0;

        switch (action)
        {
            case IpcFileExistsAction.Skip:                 return false;
            case IpcFileExistsAction.Overwrite:            return true;
            case IpcFileExistsAction.OverwriteNewer:       return remote.LastWriteUtc > localFi.LastWriteTimeUtc;
            case IpcFileExistsAction.OverwriteSize:        return remote.Size != localFi.Length;
            case IpcFileExistsAction.OverwriteSizeOrNewer: return remote.Size != localFi.Length || remote.LastWriteUtc > localFi.LastWriteTimeUtc;
            case IpcFileExistsAction.Resume:
                if (localFi.Length >= remote.Size) return false;
                mode = FileMode.OpenOrCreate;
                resumeFrom = localFi.Length;
                return true;
            // Rename is handled inline in OnDownload before reaching here.
            default:                                       return false;
        }
    }

    private static bool ResolveUploadAction(
        string action,
        FileInfo localFi,
        (long Size, DateTime LastWriteUtc) remote,
        out bool canOverride,
        out long resumeFrom)
    {
        canOverride = false;
        resumeFrom = 0;
        switch (action)
        {
            case IpcFileExistsAction.Skip:                 return false;
            case IpcFileExistsAction.Overwrite:            canOverride = true; return true;
            case IpcFileExistsAction.OverwriteNewer:       canOverride = localFi.LastWriteTimeUtc > remote.LastWriteUtc; return canOverride;
            case IpcFileExistsAction.OverwriteSize:        canOverride = localFi.Length != remote.Size; return canOverride;
            case IpcFileExistsAction.OverwriteSizeOrNewer: canOverride = localFi.Length != remote.Size || localFi.LastWriteTimeUtc > remote.LastWriteUtc; return canOverride;
            case IpcFileExistsAction.Resume:
                if (remote.Size >= localFi.Length) return false; // remote already complete or bigger
                resumeFrom = remote.Size;
                return true;
            // Rename is handled inline in OnUpload before reaching here.
            default:                                       return false;
        }
    }
}
