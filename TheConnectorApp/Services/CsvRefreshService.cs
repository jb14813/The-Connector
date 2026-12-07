namespace TheConnectorApp.Services;

/// <summary>
/// Cheap identity stamp for the tails CSV: resolved path + mtime + size.
/// Equal stamps mean "no change worth re-parsing" (2026-06-09 spec §3.1).
/// </summary>
internal readonly record struct CsvSignature(string Path, DateTime LastWriteUtc, long Length);

/// <summary>
/// Injectable seams for CsvRefreshService (UpdateCheckerOptions style).
/// v7.9.2: generic so the Copy inventory reuses the same poll; the
/// non-generic subclass below carries the aircraft defaults, and production
/// wiring lives in Form1.CreateCsvRefreshService.
/// </summary>
internal class CsvRefreshServiceOptions<TEntry>
{
    // Poll cadence — worst-case staleness of the visible list (spec Q2).
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(60);

    // Resolves the CSV path each tick. No generic default: each inventory names its own.
    public Func<string> ResolvePath { get; init; } =
        () => throw new InvalidOperationException("CsvRefreshServiceOptions.ResolvePath must be configured.");

    // Stats the file; null = unreachable/missing → treated as "no change".
    public Func<string, CsvSignature?> StatFile { get; init; } = DefaultStat;

    // Parses the CSV — always called OFF the UI thread. No generic default.
    public Func<string, List<TEntry>> LoadCsv { get; init; } =
        _ => throw new InvalidOperationException("CsvRefreshServiceOptions.LoadCsv must be configured.");

    // Marshals the apply to the UI thread; returns TRUE only when the action
    // was actually queued/run — a silently-skipped post must not wedge
    // _applyPending (review P2 round 2). Tests run synchronously, return true.
    public Func<Action, bool> PostToUi { get; init; } = a => { a(); return true; };

    // Applies a parsed list on the UI thread. Returns false to DEFER (dropdown
    // open / teardown) — the unpublished signature makes the poll retry.
    public Func<List<TEntry>, bool> ApplyOnUi { get; init; } = _ => true;

    internal static CsvSignature? DefaultStat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return new CsvSignature(path, info.LastWriteTimeUtc, info.Length);
        }
        catch
        {
            // Share down / IO error — indistinguishable from missing for our purposes.
            return null;
        }
    }
}

/// <summary>Aircraft-report options: the pre-v7.9.2 defaults, unchanged for Form1.</summary>
internal sealed class CsvRefreshServiceOptions : CsvRefreshServiceOptions<TailEntry>
{
    public CsvRefreshServiceOptions()
    {
        ResolvePath = () => AppPaths.CsvPath;      // override → near-installer probe → default
        LoadCsv = TailEntry.LoadFromCsv;
    }
}

/// <summary>
/// Part A of the 2026-06-09 spec: background change-detecting poll for the
/// tails CSV. One-shot timer re-armed per tick (no overlap), stat+parse off
/// the UI thread, apply marshalled to the UI thread, versioned publishes so a
/// manual ↻ and the poll can never double-apply (review m5), and an
/// empty-parse guard so a torn write can't wipe the list (review C1).
/// </summary>
internal class CsvRefreshService<TEntry> : IDisposable
{
    private readonly CsvRefreshServiceOptions<TEntry> _options;
    private readonly object _gate = new();  // guards _lastApplied/_version/_hasNonEmptyBaseline
    private System.Threading.Timer? _timer;
    private CsvSignature? _lastApplied;     // stamp of the list currently shown; null until seeded
    private int _version;                   // bumps on every publish — CAS token for queued applies
    private bool _hasNonEmptyBaseline;      // true once any shown list had rows (empty-parse guard)
    private bool _tickRunning;              // belt-and-suspenders; the one-shot timer is the real non-overlap guard.
                                            // Deliberately NOT under _gate: only ever touched by Tick(), which the one-shot re-arm serializes to a single thread at a time.
    private bool _applyPending;             // at most ONE queued UI apply (review P2); cleared by the apply's finally or a manual publish
    private volatile bool _disposed;

    public CsvRefreshService(CsvRefreshServiceOptions<TEntry> options)
    {
        _options = options;
    }

    /// <summary>
    /// Records the startup state. The caller stats BEFORE LoadTails (via
    /// StatCurrent) and passes that stamp here, so the seed never describes a
    /// file state NEWER than the parse on screen (review P2). First tick then
    /// no-ops unless the file changed post-launch.
    /// </summary>
    public void SeedBaseline(CsvSignature? preLoadSignature, bool currentListNonEmpty)
    {
        lock (_gate)
        {
            _lastApplied = preLoadSignature;
            _version++;
            _hasNonEmptyBaseline = currentListNonEmpty;
        }
    }

    /// <summary>
    /// Stats the CSV via the same seams the poll uses. Callers stamp BEFORE a
    /// parse and publish that stamp after — never a post-parse stat, which
    /// could record a state newer than what the UI shows (review P2).
    /// </summary>
    public CsvSignature? StatCurrent() => SafeStat(SafeResolve());

    /// <summary>Starts the one-shot poll timer; re-armed at the end of every tick.</summary>
    public void Start()
    {
        if (_disposed) return;
        _timer = new System.Threading.Timer(_ => Tick(), null,
            _options.PollInterval, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// v7.9.2: run one tick now on the pool (Copy uses this for an immediate
    /// first load and after a report-root change). Tick's own re-arm keeps the
    /// regular cadence; _tickRunning prevents overlap with a timer tick.
    /// </summary>
    public void RequestRefresh()
    {
        if (_disposed) return;
        ThreadPool.QueueUserWorkItem(_ => Tick());
    }

    /// <summary>
    /// Published by the manual ↻ after a successful reload. The caller passes
    /// the stamp it took BEFORE the reload's parse (review P2): if the file
    /// changed mid-reload, the stamp stays stale and the poll re-applies the
    /// newer file next tick — never record a state newer than what's shown.
    /// </summary>
    public void NotifyApplied(CsvSignature? preReloadSignature, bool appliedListNonEmpty)
    {
        lock (_gate)
        {
            _lastApplied = preReloadSignature;
            _version++;            // invalidates any queued poll apply (review m5)
            _applyPending = false; // a live manual apply also unsticks an orphaned pending flag
            if (appliedListNonEmpty) _hasNonEmptyBaseline = true;
        }
    }

    // Internal so tests drive ticks deterministically without the timer.
    internal void Tick()
    {
        if (_disposed || _tickRunning) return;
        _tickRunning = true;
        try
        {
            TickCore();
        }
        catch (Exception ex)
        {
            // Nothing may escape a Timer callback — an unhandled throw on a
            // pool thread takes the process down via AppDomain.UnhandledException.
            AssistantLogger.Error("CSV refresh tick failed", ex);
        }
        finally
        {
            _tickRunning = false;
            // Re-arm in finally so a thrown stat/parse still gets a next tick
            // — this is what makes "retried next tick" true (review m2).
            try { if (!_disposed) _timer?.Change(_options.PollInterval, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { /* disposed between the check and Change */ }
        }
    }

    private void TickCore()
    {
        var path = SafeResolve();
        if (path is null) return;
        var stat = SafeStat(path);
        if (stat is null) return; // unreachable — keep the last-known list (spec §3.5)
        var sig = stat.Value;

        int version;
        lock (_gate)
        {
            if (_applyPending) return; // one apply already queued — let it land; next tick picks up anything newer (review P2)
            if (_lastApplied is CsvSignature last && last == sig) return; // unchanged
            version = _version; // CAS token captured BEFORE the parse
        }

        List<TEntry> fresh;
        try { fresh = _options.LoadCsv(path); }
        catch { return; } // torn/missing mid-parse — retry next tick (signature unadvanced)

        bool baseline;
        lock (_gate) { baseline = _hasNonEmptyBaseline; }
        if (fresh.Count == 0 && baseline) return; // suspect empty — review C1

        lock (_gate) { _applyPending = true; } // block further queueing until this lands (review P2)
        var queued = false;
        try
        {
            queued = _options.PostToUi(() =>
            {
                try
                {
                    if (_disposed) return;
                    lock (_gate)
                    {
                        // A manual ↻ (or newer publish) won the race — drop this stale apply.
                        if (_version != version) return;
                    }
                    // 2026-09-09 (v7.9.2): the report root can move between the
                    // parse and this apply (Settings picker, installer repair).
                    // Never land a list parsed from the OLD path: drop it and
                    // leave the signature unpublished so the next tick stats the
                    // new sibling path (spec §6.3, §11 "Path change").
                    if (!string.Equals(SafeResolve(), sig.Path, StringComparison.OrdinalIgnoreCase)) return;
                    if (!_options.ApplyOnUi(fresh)) return; // deferred — retry next tick
                    lock (_gate)
                    {
                        _lastApplied = sig;
                        _version++;
                        if (fresh.Count > 0) _hasNonEmptyBaseline = true;
                    }
                }
                finally
                {
                    lock (_gate) { _applyPending = false; } // every exit path re-opens the pipeline
                }
            });
        }
        finally
        {
            // A rejected or thrown post queued NOTHING — the closure's finally
            // will never run, so re-open the pipeline here instead of wedging
            // the poll forever (review P2 round 2). A throw still surfaces to
            // Tick's catch (logged) and the one-shot re-arm.
            if (!queued) { lock (_gate) { _applyPending = false; } }
        }
    }

    private string? SafeResolve()
    {
        try { return _options.ResolvePath(); }
        catch { return null; } // near-installer probe can throw on odd shares
    }

    private CsvSignature? SafeStat(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return _options.StatFile(path); }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
    }
}

/// <summary>Aircraft-report service: keeps Form1's `CsvRefreshService` name and ctor.</summary>
internal sealed class CsvRefreshService : CsvRefreshService<TailEntry>
{
    public CsvRefreshService(CsvRefreshServiceOptions options) : base(options)
    {
    }
}
