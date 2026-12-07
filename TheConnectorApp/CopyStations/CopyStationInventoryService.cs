using TheConnectorApp.Services;

namespace TheConnectorApp.CopyStations;

// Copy's inventory poll: the shared CsvRefreshService engine pointed at the
// sibling copy_station_info.csv with the Copy parser. Publishes complete
// immutable snapshots only; a missing/torn/invalid file leaves the last good
// list in place because the engine never advances its signature on failure
// (spec §6.3). The first load is requested immediately on Start().
internal sealed class CopyStationInventoryService : IDisposable
{
    private readonly CsvRefreshService<CopyStationEntry> _refresh;
    private readonly object _gate = new();
    private IReadOnlyList<CopyStationEntry> _current = Array.Empty<CopyStationEntry>();
    private bool _hasSnapshot;
    private bool _disposed;

    public CopyStationInventoryService(
        Func<string> resolvePath,
        Func<Action, bool> postToUi,
        Func<string, List<CopyStationEntry>>? load = null,
        Func<string, CsvSignature?>? stat = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(resolvePath);
        ArgumentNullException.ThrowIfNull(postToUi);
        _refresh = new CsvRefreshService<CopyStationEntry>(new CsvRefreshServiceOptions<CopyStationEntry>
        {
            PollInterval = pollInterval ?? TimeSpan.FromSeconds(60), // same cadence as the aircraft report
            ResolvePath = resolvePath,
            StatFile = stat ?? CsvRefreshServiceOptions<CopyStationEntry>.DefaultStat,
            LoadCsv = load ?? CopyStationCsvParser.Load,
            PostToUi = postToUi,
            ApplyOnUi = Apply,
        });
    }

    // Raised on the UI thread (through postToUi) with the new complete snapshot.
    public event Action<IReadOnlyList<CopyStationEntry>>? SnapshotPublished;

    public bool HasSnapshot
    {
        get { lock (_gate) return _hasSnapshot; }
    }

    public IReadOnlyList<CopyStationEntry> Current
    {
        get { lock (_gate) return _current; }
    }

    public void Start()
    {
        if (_disposed) return;
        _refresh.Start();
        _refresh.RequestRefresh(); // immediate first load; timer continues at the poll interval
    }

    // Report root changed (Settings picker) → stat the new sibling path now.
    public void RequestRefresh()
    {
        if (_disposed) return;
        _refresh.RequestRefresh();
    }

    // Deterministic tick for tests (no timer, no thread pool).
    internal void TickNow()
    {
        if (_disposed) return;
        _refresh.Tick();
    }

    private bool Apply(List<CopyStationEntry> fresh)
    {
        if (_disposed) return false;
        var snapshot = Array.AsReadOnly(fresh.ToArray());
        lock (_gate)
        {
            _current = snapshot;
            _hasSnapshot = true;
        }

        SnapshotPublished?.Invoke(snapshot);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refresh.Dispose();
    }
}
