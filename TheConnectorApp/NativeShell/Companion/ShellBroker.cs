using System.Buffers.Binary;
using System.Diagnostics;

namespace TheConnectorApp.NativeShell.Companion;

// All protocol/session state belongs to this one loop. There is one pending read,
// one awaited write and no work queue behind the pipe's writer semaphore.
internal sealed class ShellBroker : IAsyncDisposable
{
    private readonly ConnectionContext context;
    private readonly Guid contextId;
    private readonly Guid launchId;
    private readonly ShellSessionOwner owner;
    private readonly List<Record> records = new(3);
    private readonly object gate = new();
    private readonly TaskCompletionSource revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource quiesced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? presentation;
    private Task? run;
    private ShellPipe? activePipe;
    private ShellCompanionStopReason? stopReason;
    private ulong lastRequest;
    private long lastGeneration;
    private int rotation;
    internal Task Quiesced => quiesced.Task;
    internal Task Revoked => revoked.Task;
    internal ShellCompanionStopReason StopReason { get { lock (gate) return stopReason ?? ShellCompanionStopReason.PipeFailed; } }

    public ShellBroker(ConnectionContext context, Guid contextId, Guid launchId, ShellSessionOwner owner)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(owner);
        if (contextId == Guid.Empty || launchId == Guid.Empty) throw new ArgumentException("Missing shell identity.");
        this.context = context; this.contextId = contextId; this.launchId = launchId; this.owner = owner;
    }

    public Task RunAsync(ShellPipe pipe, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        lock (gate)
        {
            if (run is not null) throw new InvalidOperationException("Shell broker already started.");
            if (!pipe.IsAuthenticated || pipe.LaunchId != launchId) throw new InvalidOperationException("Shell pipe is not bound.");
            activePipe = pipe;
            return run = RunCoreAsync(pipe, lifetime);
        }
    }

    internal Task PresentAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (stopReason is not null) return Task.FromException(new IOException("Shell presentation ended."));
            return (presentation ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(cancellationToken);
        }
    }

    public void Revoke(ShellCompanionStopReason reason)
    {
        lock (gate) { stopReason ??= reason; revoked.TrySetResult(); }
    }

    private async Task RunCoreAsync(ShellPipe pipe, CancellationToken lifetime)
    {
        using var registration = lifetime.Register(() => Revoke(ShellCompanionStopReason.ApplicationExit));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(30));
        Task<ShellFrame>? read = null;
        try
        {
            ShellOwnerSnapshot? announced = null;
            read = pipe.ReadAsync(CancellationToken.None);
            var tick = timer.WaitForNextTickAsync().AsTask();
            while (!revoked.Task.IsCompleted)
            {
                var snapshot = owner.GetSnapshot();
                lastGeneration = Math.Max(lastGeneration, snapshot.Generation);
                InvalidateRetained(snapshot);
                if (snapshot != announced)
                {
                    var payload = new byte[8];
                    BinaryPrimitives.WriteUInt32LittleEndian(payload, snapshot.Available ? 1u : 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)snapshot.ReservedCount);
                    await pipe.WriteAsync(new(ShellFrameKind.Availability, 8, launchId, Guid.Empty,
                        snapshot.Generation, snapshot.InvalidationRevision, 0, 0), payload, CancellationToken.None).ConfigureAwait(false);
                    announced = snapshot;
                }
                TaskCompletionSource? present;
                lock (gate) { present = presentation; presentation = null; }
                if (present is not null)
                {
                    try
                    {
                        await pipe.WriteAsync(new(ShellFrameKind.PresentWindow, 0, launchId, Guid.Empty, 0, 0, 0, 0),
                            ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
                        present.TrySetResult();
                    }
                    catch { present.TrySetException(new IOException("Shell presentation ended.")); throw; }
                }
                await ServiceRecordsAsync(pipe).ConfigureAwait(false);
                var next = await Task.WhenAny(read, tick, revoked.Task).ConfigureAwait(false);
                if (revoked.Task.IsCompleted) break;
                if (next == read)
                {
                    await DispatchAsync(pipe, await read.ConfigureAwait(false)).ConfigureAwait(false);
                    read = pipe.ReadAsync(CancellationToken.None);
                }
                if (tick.IsCompleted) { await tick.ConfigureAwait(false); tick = timer.WaitForNextTickAsync().AsTask(); }
            }
        }
        catch (InvalidDataException) { Revoke(ShellCompanionStopReason.ProtocolFailed); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or System.Security.SecurityException)
        { Revoke(ShellCompanionStopReason.PipeFailed); }
        finally
        {
            Revoke(ShellCompanionStopReason.PipeFailed);
            foreach (var record in records) record.Session.Close();
            lock (gate) { presentation?.TrySetException(new IOException("Shell presentation ended.")); presentation = null; }
            // Host now owns the only final CloseCompanion write and existing job grace.
            // Do not cancel the pipe reader before that write: cancellation is launch-wide.
            quiesced.TrySetResult();
            try
            {
                if (read is not null) await ObserveReadAsync(read).ConfigureAwait(false);
            }
            finally
            {
                // Even an unexpected reader fault cannot release launch ownership
                // before the actual channel constructors/readers/writers/disposal settle.
                await Task.WhenAll(records.Select(r => r.Session.Completion)).ConfigureAwait(false);
                records.Clear();
                GC.KeepAlive(context); GC.KeepAlive(contextId);
            }
        }
    }

    private static async Task ObserveReadAsync(Task<ShellFrame> read)
    {
        try { await read.ConfigureAwait(false); }
        // Protocol validation uses InvalidDataException, which is not an IOException.
        catch (Exception e) when (e is InvalidDataException or IOException or OperationCanceledException or ObjectDisposedException or System.Security.SecurityException) { }
    }

    private async Task DispatchAsync(ShellPipe pipe, ShellFrame frame)
    {
        var h = frame.Header;
        if (h.LaunchId != launchId) throw new InvalidDataException("Wrong shell launch.");
        InvalidateRetained(owner.GetSnapshot());
        if (h.Kind == ShellFrameKind.OpenRequest)
        {
            var snapshot = owner.GetSnapshot();
            lastGeneration = Math.Max(lastGeneration, snapshot.Generation);
            if (h.Generation > lastGeneration || h.InvalidationRevision > snapshot.InvalidationRevision)
                throw new InvalidDataException("Future shell snapshot.");
            if (h.OpenRequestId <= lastRequest)
            {
                var existing = records.Find(r => r.Request == h.OpenRequestId);
                if (existing is not null && (existing.Generation != h.Generation || existing.Revision != h.InvalidationRevision))
                    throw new InvalidDataException("Wrong shell association.");
                return; // Already issued: never reserve or replay a result.
            }
            lastRequest = h.OpenRequestId;
            uint result = 2;
            ShellSession? session = null;
            if (records.Count < 3)
            {
                var columns = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(frame.Payload.Span));
                var rows = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(frame.Payload.Span[4..]));
                if (owner.TryOpen(columns, rows, h.Generation, h.InvalidationRevision, out session)) result = 0;
                else result = owner.GetSnapshot().ReservedCount >= 3 ? 2u : 1u;
            }
            if (session is not null) records.Add(new(session, h));
            var payload = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(payload, result);
            await pipe.WriteAsync(h with { Kind = ShellFrameKind.OpenResult, PayloadLength = 4, SessionId = session?.Id ?? Guid.Empty },
                payload, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        if (h.OpenRequestId > lastRequest) throw new InvalidDataException("Unissued shell request.");
        var record = records.Find(r => r.Request == h.OpenRequestId);
        if (record is null) return; // Bounded stale handling; no tombstone collection.
        if (h.Generation != record.Generation || h.InvalidationRevision != record.Revision ||
            (h.Kind != ShellFrameKind.CancelOpen && h.SessionId != record.Session.Id))
            throw new InvalidDataException("Wrong shell association.");
        if (record.Discard || record.Notified) return;
        switch (h.Kind)
        {
            case ShellFrameKind.CancelOpen:
                record.Session.End(ShellEndReason.Canceled, "Shell canceled.", true); break;
            case ShellFrameKind.CloseSession:
                record.Session.Close(); break;
            case ShellFrameKind.Resize:
                record.Session.Resize((int)BinaryPrimitives.ReadUInt32LittleEndian(frame.Payload.Span),
                    (int)BinaryPrimitives.ReadUInt32LittleEndian(frame.Payload.Span[4..])); break;
            case ShellFrameKind.InputText:
                var text = ShellWire.DecodeText(frame.Payload.Span);
                if ((ulong)text.Length > ulong.MaxValue - record.Input || h.TextOffset != record.Input + (ulong)text.Length)
                    throw new InvalidDataException("Invalid shell input boundary.");
                if (record.Session.TryQueueInput(text))
                {
                    record.Input = h.TextOffset;
                    await SendAsync(pipe, record, ShellFrameKind.InputAccepted, [], record.Input).ConfigureAwait(false);
                }
                break;
            case ShellFrameKind.OutputConsumed:
                record.Credit.Acknowledge(h.TextOffset);
                if (h.TextOffset != record.Acknowledged) record.Progress = Stopwatch.GetTimestamp();
                record.Acknowledged = h.TextOffset;
                break;
            default: throw new InvalidDataException("Invalid broker command.");
        }
    }

    private void InvalidateRetained(ShellOwnerSnapshot snapshot)
    {
        foreach (var record in records)
        {
            if (snapshot.InvalidationRevision != record.Revision || !snapshot.Available || snapshot.Generation != record.Generation)
            {
                record.Session.End(ShellEndReason.TransportChanged, "Shell transport changed.", true);
                record.Discard = true;
            }
        }
    }

    private async Task ServiceRecordsAsync(ShellPipe pipe)
    {
        var count = records.Count;
        for (int n = 0; n < count; n++)
        {
            var r = records[(rotation + n) % count];
            if (r.Notified) continue;
            if (!r.Session.Ready.IsCompleted && Stopwatch.GetElapsedTime(r.Created) >= TimeSpan.FromSeconds(15))
                r.Session.End(ShellEndReason.ConsumerStalled, "Shell ready timed out.", true);
            if (r.Sent != r.Acknowledged && Stopwatch.GetElapsedTime(r.Progress) >= TimeSpan.FromSeconds(30))
            {
                r.Session.End(ShellEndReason.ConsumerStalled, "Shell consumer stalled.", true);
                // The transport may have completed at EOF before presentation
                // stalled. Do not rewrite its first end; report this drain failure.
                r.DrainFailure = ShellEndReason.ConsumerStalled;
            }
            var end = r.Session.EndInfo;
            r.Discard |= end?.DiscardOutput == true;
            if (!r.Ready && r.Session.Ready.IsCompletedSuccessfully && r.Session.Ready.Result && !r.Discard)
            {
                await SendAsync(pipe, r, ShellFrameKind.SessionReady, []).ConfigureAwait(false);
                r.Ready = true;
            }
            // Readiness can win immediately after the check above. Leave its
            // output queued until the next tick announces Ready first.
            if (!r.Discard && r.Ready && r.Credit.TryReserve(4096, out var reservation))
            {
                var text = r.Session.DrainOutput(reservation.ReservedUnits);
                InvalidateRetained(owner.GetSnapshot());
                if (text.Length == 0 || r.Discard) r.Credit.Cancel(reservation);
                else
                {
                    if (r.Sent == r.Acknowledged) r.Progress = Stopwatch.GetTimestamp();
                    r.Sent = r.Credit.Commit(reservation, text.Length);
                    await SendAsync(pipe, r, ShellFrameKind.OutputText, ShellWire.EncodeText(text), r.Sent).ConfigureAwait(false);
                }
            }
            end = r.Session.EndInfo;
            r.Discard |= end?.DiscardOutput == true;
            if (end is not null && (r.Discard || (r.Ready && r.Session.PendingOutputCharacters == 0 && r.Sent == r.Acknowledged)))
            {
                var payload = new byte[8];
                BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)(r.DrainFailure ?? end.Value.Reason));
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2), r.Discard ? (ushort)1 : (ushort)0);
                await SendAsync(pipe, r, ShellFrameKind.SessionEnded, payload).ConfigureAwait(false);
                r.Notified = true;
            }
        }
        if (count > 0) rotation = (rotation + 1) % count;
        records.RemoveAll(r => r.Notified && r.Session.Completion.IsCompleted);
        if (records.Count > 0) rotation %= records.Count;
    }

    private Task SendAsync(ShellPipe pipe, Record record, ShellFrameKind kind, byte[] payload, ulong offset = 0) =>
        pipe.WriteAsync(new(kind, (uint)payload.Length, launchId, record.Session.Id, record.Generation, record.Revision,
            record.Request, offset), payload, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        Revoke(ShellCompanionStopReason.UserClosed);
        Task? running; ShellPipe? pipe;
        lock (gate) { running = run; pipe = activePipe; }
        if (running is not null)
        {
            await Quiesced.ConfigureAwait(false);
            pipe?.Dispose();
            await running.ConfigureAwait(false);
        }
    }

    private sealed class Record(ShellSession session, ShellFrameHeader request)
    {
        internal readonly ShellSession Session = session;
        internal readonly ulong Request = request.OpenRequestId;
        internal readonly long Generation = request.Generation, Revision = request.InvalidationRevision;
        internal readonly long Created = Stopwatch.GetTimestamp();
        internal readonly ShellCreditWindow Credit = new();
        internal long Progress = Stopwatch.GetTimestamp();
        internal ulong Input, Sent, Acknowledged;
        internal bool Ready, Discard, Notified;
        internal ShellEndReason? DrainFailure;
    }
}
