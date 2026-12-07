using System.Net;
using System.Net.Sockets;

namespace TheConnectorApp;

// v7.9.2: the scheduling core of FleetMonitor, made generic so the Copy
// companion runs the same cadence, backoff, concurrency cap, generation
// guard, and sequence-ordered publishing against its own entry type. Every
// constant below is Fleet's live value; do not tune here.
internal class ReachabilityMonitor<TEntry> : IDisposable where TEntry : class
{
    private static readonly TimeSpan SchedulerPeriod = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan OnlineInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan[] OfflineIntervals =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120),
        TimeSpan.FromSeconds(300),
        TimeSpan.FromSeconds(900)
    ];

    private readonly object _gate = new();
    private readonly object _publishGate = new();
    private readonly IFleetPingProbe _probe;
    private readonly TimeProvider _clock;
    private readonly IFleetJitter _jitter;
    private readonly Func<TEntry, string?> _ipSelector;      // how to read the probe address off an entry
    private readonly ReachabilityRowOrder _rowOrder;         // Fleet: OnlineFirst; Copy: InventoryOrder
    private readonly Action<ReachabilitySnapshot<TEntry>> _publish;
    private readonly SemaphoreSlim _concurrency = new(16, 16);
    private readonly ITimer _scheduler;
    private TEntry[] _inventory = Array.Empty<TEntry>();
    private Dictionary<IPAddress, TargetState> _targets = new();
    private CancellationTokenSource? _generationCancellation;
    private ReachabilitySnapshot<TEntry> _currentSnapshot = ReachabilitySnapshot<TEntry>.Empty;
    private long _generation;
    private long _snapshotSequence;
    private long _publishedSnapshotSequence;
    private int _schedulerActive;
    private bool _open;
    private bool _disposed;

    public ReachabilityMonitor(
        IFleetPingProbe probe,
        TimeProvider clock,
        IFleetJitter jitter,
        Func<TEntry, string?> ipSelector,
        ReachabilityRowOrder rowOrder,
        Action<ReachabilitySnapshot<TEntry>> publish)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _jitter = jitter ?? throw new ArgumentNullException(nameof(jitter));
        _ipSelector = ipSelector ?? throw new ArgumentNullException(nameof(ipSelector));
        _rowOrder = rowOrder;
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
        _scheduler = _clock.CreateTimer(
            static state => ((ReachabilityMonitor<TEntry>)state!).OnSchedulerTick(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _open;
            }
        }
    }

    public ReachabilitySnapshot<TEntry> CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    public void UpdateInventory(IReadOnlyList<TEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        ReachabilitySnapshot<TEntry>? snapshot = null;
        bool rearm = false;
        lock (_gate)
        {
            ThrowIfDisposed();
            _inventory = entries.ToArray();
            if (!_open)
            {
                return;
            }

            var now = _clock.GetUtcNow();
            var reconciled = new Dictionary<IPAddress, TargetState>();
            foreach (var entry in _inventory)
            {
                if (!TryParseIpv4(_ipSelector(entry), out var address) || reconciled.ContainsKey(address))
                {
                    continue;
                }

                if (_targets.TryGetValue(address, out var retained))
                {
                    reconciled.Add(address, retained);
                }
                else
                {
                    reconciled.Add(address, new TargetState(address, now));
                    rearm = true;
                }
            }

            _targets = reconciled;
            snapshot = CaptureSnapshotLocked();
        }

        Publish(snapshot);
        if (rearm)
        {
            _scheduler.Change(SchedulerPeriod, SchedulerPeriod);
        }
    }

    public void Open()
    {
        ReachabilitySnapshot<TEntry> snapshot;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_open)
            {
                return;
            }

            _open = true;
            _generation++;
            _generationCancellation = new CancellationTokenSource();
            var now = _clock.GetUtcNow();
            _targets = new Dictionary<IPAddress, TargetState>();
            foreach (var entry in _inventory)
            {
                if (TryParseIpv4(_ipSelector(entry), out var address) && !_targets.ContainsKey(address))
                {
                    _targets.Add(address, new TargetState(address, now));
                }
            }

            snapshot = CaptureSnapshotLocked();
        }

        Publish(snapshot);
        _scheduler.Change(SchedulerPeriod, SchedulerPeriod);
    }

    public void Close()
    {
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            if (_disposed || !_open)
            {
                return;
            }

            _open = false;
            _generation++;
            cancellation = _generationCancellation;
            _generationCancellation = null;
        }

        _scheduler.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    public bool ObserveOnline(string? ip, long latencyMs)
    {
        if (!TryParseIpv4(ip, out var address))
        {
            return false;
        }

        ReachabilitySnapshot<TEntry>? snapshot = null;
        lock (_gate)
        {
            if (_disposed || !_open || !_targets.TryGetValue(address, out var target))
            {
                return false;
            }

            target.Revision++;
            target.Status = FleetReachabilityStatus.Online;
            target.CountedStatus = FleetReachabilityStatus.Online;
            target.LatencyMs = Math.Max(0, latencyMs);
            target.FailureCount = 0;
            target.DueAt = _clock.GetUtcNow() + _jitter.Apply(OnlineInterval);
            snapshot = CaptureSnapshotLocked();
        }

        Publish(snapshot);
        return true;
    }

    private void OnSchedulerTick()
    {
        if (Interlocked.Exchange(ref _schedulerActive, 1) != 0)
        {
            return;
        }

        try
        {
            List<(TargetState Target, long Generation, CancellationToken Token)> due = [];
            lock (_gate)
            {
                if (_disposed || !_open || _generationCancellation is null)
                {
                    return;
                }

                var now = _clock.GetUtcNow();
                foreach (var target in _targets.Values)
                {
                    if (!target.Queued && !target.InFlight && target.DueAt <= now)
                    {
                        target.Queued = true;
                        due.Add((target, _generation, _generationCancellation.Token));
                    }
                }
            }

            foreach (var item in due)
            {
                _ = RunProbeAsync(item.Target, item.Generation, item.Token);
            }
        }
        finally
        {
            Volatile.Write(ref _schedulerActive, 0);
        }
    }

    private async Task RunProbeAsync(TargetState target, long generation, CancellationToken cancellationToken)
    {
        bool leaseHeld = false;
        bool probeStarted = false;
        long startRevision = 0;
        ReachabilitySnapshot<TEntry>? checkingSnapshot = null;
        try
        {
            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            leaseHeld = true;

            lock (_gate)
            {
                if (!IsCurrentTargetLocked(target, generation) || cancellationToken.IsCancellationRequested)
                {
                    ClearQueuedIfCurrentLocked(target, generation);
                    return;
                }

                if (target.DueAt > _clock.GetUtcNow())
                {
                    target.Queued = false;
                    return;
                }

                target.Queued = false;
                target.InFlight = true;
                target.Status = FleetReachabilityStatus.Checking;
                startRevision = target.Revision;
                probeStarted = true;
                checkingSnapshot = CaptureSnapshotLocked();
            }

            Publish(checkingSnapshot);

            FleetPingReply reply;
            try
            {
                reply = await _probe.PingAsync(target.Address, PingTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                reply = new FleetPingReply(false, 0);
            }

            ReachabilitySnapshot<TEntry>? completionSnapshot = null;
            lock (_gate)
            {
                if (!IsCurrentTargetLocked(target, generation))
                {
                    return;
                }

                target.InFlight = false;
                if (target.Revision != startRevision)
                {
                    return;
                }

                var now = _clock.GetUtcNow();
                if (reply.Success)
                {
                    target.Status = FleetReachabilityStatus.Online;
                    target.CountedStatus = FleetReachabilityStatus.Online;
                    target.LatencyMs = Math.Max(0, reply.LatencyMs);
                    target.FailureCount = 0;
                    target.DueAt = now + _jitter.Apply(OnlineInterval);
                }
                else
                {
                    target.Status = FleetReachabilityStatus.Offline;
                    target.CountedStatus = FleetReachabilityStatus.Offline;
                    target.LatencyMs = null;
                    target.FailureCount++;
                    int intervalIndex = Math.Min(target.FailureCount - 1, OfflineIntervals.Length - 1);
                    target.DueAt = now + _jitter.Apply(OfflineIntervals[intervalIndex]);
                }

                completionSnapshot = CaptureSnapshotLocked();
            }

            Publish(completionSnapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                ClearQueuedIfCurrentLocked(target, generation);
            }
        }
        finally
        {
            if (probeStarted)
            {
                lock (_gate)
                {
                    if (IsCurrentTargetLocked(target, generation))
                    {
                        target.InFlight = false;
                    }
                }
            }

            if (leaseHeld)
            {
                _concurrency.Release();
            }
        }
    }

    private bool IsCurrentTargetLocked(TargetState target, long generation) =>
        !_disposed &&
        _open &&
        generation == _generation &&
        _targets.TryGetValue(target.Address, out var current) &&
        ReferenceEquals(current, target);

    private void ClearQueuedIfCurrentLocked(TargetState target, long generation)
    {
        if (IsCurrentTargetLocked(target, generation))
        {
            target.Queued = false;
        }
    }

    private ReachabilitySnapshot<TEntry> CaptureSnapshotLocked()
    {
        IEnumerable<(ReachabilityRow<TEntry> Row, int Index)> rows = _inventory
            .Select((entry, index) => (Row: CreateRowLocked(entry), Index: index));
        if (_rowOrder == ReachabilityRowOrder.OnlineFirst)
        {
            // Fleet's live behavior: settled-online rows float to the top,
            // stable by inventory index within each bucket.
            rows = rows
                .OrderBy(item => item.Row.CountedStatus == FleetReachabilityStatus.Online ? 0 : 1)
                .ThenBy(item => item.Index);
        }

        return new ReachabilitySnapshot<TEntry>(
            Array.AsReadOnly(rows.Select(item => item.Row).ToArray()),
            ++_snapshotSequence);
    }

    private ReachabilityRow<TEntry> CreateRowLocked(TEntry entry)
    {
        if (!TryParseIpv4(_ipSelector(entry), out var address) || !_targets.TryGetValue(address, out var target))
        {
            return new ReachabilityRow<TEntry>(
                entry,
                FleetReachabilityStatus.InvalidIp,
                FleetReachabilityStatus.InvalidIp,
                null);
        }

        return new ReachabilityRow<TEntry>(entry, target.Status, target.CountedStatus, target.LatencyMs);
    }

    private void Publish(ReachabilitySnapshot<TEntry>? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        lock (_publishGate)
        {
            if (snapshot.Sequence <= _publishedSnapshotSequence)
            {
                return;
            }

            _publishedSnapshotSequence = snapshot.Sequence;
            Volatile.Write(ref _currentSnapshot, snapshot);
            _publish(snapshot);
        }
    }

    private static bool TryParseIpv4(string? text, out IPAddress address)
    {
        if (IPAddress.TryParse(text?.Trim(), out var parsed) &&
            parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            address = parsed;
            return true;
        }

        address = IPAddress.None;
        return false;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _open = false;
            _generation++;
            cancellation = _generationCancellation;
            _generationCancellation = null;
        }

        _scheduler.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _scheduler.Dispose();
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private sealed class TargetState
    {
        public TargetState(IPAddress address, DateTimeOffset dueAt)
        {
            Address = address;
            DueAt = dueAt;
        }

        public IPAddress Address { get; }
        public FleetReachabilityStatus Status { get; set; } = FleetReachabilityStatus.Unknown;
        public FleetReachabilityStatus CountedStatus { get; set; } = FleetReachabilityStatus.Unknown;
        public long? LatencyMs { get; set; }
        public int FailureCount { get; set; }
        public DateTimeOffset DueAt { get; set; }
        public long Revision { get; set; }
        public bool Queued { get; set; }
        public bool InFlight { get; set; }
    }
}
