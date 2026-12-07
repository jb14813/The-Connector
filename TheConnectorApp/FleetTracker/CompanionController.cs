using TheConnectorApp.Services;

namespace TheConnectorApp;

// v7.9.2: generic panel contract. IFleetTrackerPanel below narrows it to
// TailEntry so FleetTrackerForm and the Fleet test fakes compile unchanged.
internal interface ICompanionPanel<TEntry> : IDisposable where TEntry : class
{
    event Action<TEntry>? SelectionRequested;
    bool Visible { get; }
    int GetPreferredWidth(int dpi);
    int GetMinimumWidth(int dpi);
    void UpdateSnapshot(ReachabilitySnapshot<TEntry> snapshot);
    void ShowOwned(Form owner);
    void SetDockBounds(Rectangle bounds, bool raiseToTop);
    void HidePanel();
    void ClearSelectionHighlight();
}

internal interface IFleetTrackerPanel : ICompanionPanel<TailEntry>
{
}

internal interface IFleetTrackerToggleTab : IDisposable
{
    event Action? ToggleRequested;
    bool Visible { get; }
    void SetDockState(Rectangle bounds, bool open, bool available, FleetTrackerDockSide side);
    void ShowOwned(Form owner);
    void HideTab();
}

// v7.9.2: everything FleetTrackerController did that is not Fleet-specific:
// owner-window event wiring, dock geometry, tab slot placement, open/close,
// monitor lifecycle, UI-thread snapshot marshaling, disposal. Fleet and Copy
// are thin subclasses that only choose panel, tab, monitor, and name.
internal abstract class CompanionController<TEntry> : ICompanionDockMember, IDisposable where TEntry : class
{
    private readonly Form _owner;
    private readonly ICompanionPanel<TEntry> _panel;
    private readonly IFleetTrackerToggleTab _tab;
    private readonly ReachabilityMonitor<TEntry> _monitor;
    private readonly CompanionDockCoordinator? _dock;
    private readonly int _tabSlot;
    private readonly string _name;
    private long _latestSnapshotSequence;
    private bool _open;
    private bool _disposed;

    protected CompanionController(
        Form owner,
        ICompanionPanel<TEntry> panel,
        IFleetTrackerToggleTab tab,
        Func<Action<ReachabilitySnapshot<TEntry>>, ReachabilityMonitor<TEntry>> monitorFactory,
        CompanionDockCoordinator? dock,
        string name)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _panel = panel ?? throw new ArgumentNullException(nameof(panel));
        _tab = tab ?? throw new ArgumentNullException(nameof(tab));
        ArgumentNullException.ThrowIfNull(monitorFactory);
        _name = name ?? throw new ArgumentNullException(nameof(name));
        // The factory receives our PublishSnapshot so the subclass can build a
        // concretely-typed monitor (FleetMonitor) without the base needing to
        // know the type.
        _monitor = monitorFactory(PublishSnapshot);
        _dock = dock;
        _tabSlot = dock?.Register(this) ?? 0; // no coordinator = single companion at slot 0

        _panel.SelectionRequested += OnSelectionRequested;
        _tab.ToggleRequested += OnToggleRequested;
        _owner.HandleCreated += OnOwnerStateChanged;
        _owner.Shown += OnOwnerStateChanged;
        _owner.LocationChanged += OnOwnerGeometryChanged;
        _owner.SizeChanged += OnOwnerGeometryChanged;
        _owner.DpiChanged += OnOwnerGeometryChanged;
        _owner.Resize += OnOwnerStateChanged;
        _owner.VisibleChanged += OnOwnerStateChanged;
        _owner.FormClosing += OnOwnerFormClosing;

        UpdateForOwnerState();
    }

    public event Action<TEntry>? SelectionRequested;
    public event Action? ToggleRequested;

    public bool IsOpen => _open;
    public bool IsMonitoring => _monitor.IsOpen;
    public int TabSlot => _tabSlot;

    protected ReachabilityMonitor<TEntry> MonitorCore => _monitor;
    protected Form Owner => _owner;
    protected bool IsDisposed => _disposed;

    public void UpdateInventory(IReadOnlyList<TEntry> entries)
    {
        if (_disposed)
        {
            return;
        }

        _monitor.UpdateInventory(entries);
    }

    public bool ObserveOnline(string? ip, long latencyMs) =>
        !_disposed && _monitor.ObserveOnline(ip, latencyMs);

    public void ClearSelectionHighlight()
    {
        if (!_disposed)
        {
            _panel.ClearSelectionHighlight();
        }
    }

    // ICompanionDockMember: a sibling is opening; close quietly if we are open.
    public void CloseIfOpen()
    {
        if (_open)
        {
            Toggle();
        }
    }

    internal void Toggle()
    {
        if (_disposed)
        {
            return;
        }

        if (_open)
        {
            _open = false;
            _monitor.Close();
            _panel.HidePanel();
            PositionTab();
            return;
        }

        if (!IsOwnerVisible())
        {
            return;
        }

        _dock?.NotifyOpening(this); // at-most-one-open rule (spec §5.1)
        _open = true;
        _monitor.Open();
        ShowOpenPanel(raiseToTop: true);
    }

    internal void UpdateForOwnerState()
    {
        if (_disposed || !_owner.IsHandleCreated)
        {
            return;
        }

        if (!IsOwnerVisible())
        {
            _panel.HidePanel();
            _tab.HideTab();
            return;
        }

        if (_open)
        {
            ShowOpenPanel(raiseToTop: false);
        }
        else
        {
            PositionTab();
        }
    }

    private void OnToggleRequested()
    {
        try
        {
            if (ToggleRequested is { } requested) requested();
            else Toggle();
        }
        catch (Exception ex)
        {
            AssistantLogger.Error($"{_name} toggle failed", ex);
        }
    }

    private void OnSelectionRequested(TEntry entry) => SelectionRequested?.Invoke(entry);

    private void OnOwnerStateChanged(object? sender, EventArgs e) => UpdateForOwnerState();

    private void OnOwnerGeometryChanged(object? sender, EventArgs e) => RedockOrPositionTab();

    private void OnOwnerFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!e.Cancel)
        {
            Dispose();
        }
    }

    private void RedockOrPositionTab()
    {
        if (_disposed || !_owner.IsHandleCreated || !IsOwnerVisible())
        {
            return;
        }

        if (_open)
        {
            var layout = ComputeLayout(sidecarOpen: true);
            _panel.SetDockBounds(layout.SidecarBounds, raiseToTop: false);
            _tab.SetDockState(layout.TabBounds, open: true, available: true, side: layout.Side);
            ShowTabIfNeeded();
        }
        else
        {
            PositionTab();
        }
    }

    private void ShowOpenPanel(bool raiseToTop)
    {
        if (!IsOwnerVisible())
        {
            PositionTab();
            return;
        }

        var layout = ComputeLayout(sidecarOpen: true);
        if (raiseToTop)
        {
            _owner.Activate();
        }

        _panel.ShowOwned(_owner);
        _panel.SetDockBounds(layout.SidecarBounds, raiseToTop);
        _tab.SetDockState(layout.TabBounds, open: true, available: true, side: layout.Side);
        ShowTabIfNeeded();
    }

    private void PositionTab()
    {
        if (_disposed || !_owner.IsHandleCreated || !IsOwnerVisible())
        {
            return;
        }

        var layout = ComputeLayout(sidecarOpen: false);
        _tab.SetDockState(layout.TabBounds, open: false, available: true, side: layout.Side);
        ShowTabIfNeeded();
    }

    private FleetTrackerDockLayout ComputeLayout(bool sidecarOpen)
    {
        var connectorBounds = NativeMethods.GetVisibleBounds(_owner.Handle);
        if (connectorBounds == Rectangle.Empty)
        {
            connectorBounds = _owner.Bounds;
        }

        var workArea = NativeMethods.GetMonitorWorkArea(_owner.Handle);
        if (workArea == Rectangle.Empty)
        {
            workArea = Screen.FromControl(_owner).WorkingArea;
        }

        int titleBarHeight;
        if (_owner.IsHandleCreated && connectorBounds != Rectangle.Empty)
        {
            var clientOriginScreen = _owner.PointToScreen(Point.Empty);
            titleBarHeight = Math.Max(0, clientOriginScreen.Y - connectorBounds.Top);
        }
        else
        {
            titleBarHeight = SystemInformation.CaptionHeight;
        }

        int dpi = NativeMethods.GetDpiForWindowOrDefault(_owner.Handle);
        // Tab count comes from the registered companions so the tab group's
        // bottom clamp accounts for every tab (spec §10).
        int tabCount = Math.Max(1, _dock?.RegisteredCount ?? 1);
        var layout = FleetTrackerDockGeometry.Compute(
            connectorBounds,
            workArea,
            _panel.GetPreferredWidth(dpi),
            sidecarOpen,
            titleBarHeight,
            _panel.GetMinimumWidth(dpi),
            tabCount: tabCount,
            dpi: dpi);
        if (_tabSlot > 0)
        {
            // Same sidecar rectangle for every companion (only one is ever
            // open); only the tab handle moves down by its slot.
            layout = layout with
            {
                TabBounds = FleetTrackerDockGeometry.PlaceAdjacentTab(layout.TabBounds, _tabSlot, dpi)
            };
        }

        return layout;
    }

    private bool IsOwnerVisible() =>
        _owner.Visible &&
        _owner.ShowInTaskbar &&
        _owner.WindowState != FormWindowState.Minimized;

    private void ShowTabIfNeeded()
    {
        if (!_tab.Visible)
        {
            _tab.ShowOwned(_owner);
        }
    }

    // protected (not private): FleetTrackerControllerTests reflects this by
    // name on the derived type, and reflection never returns base-private
    // members.
    protected void PublishSnapshot(ReachabilitySnapshot<TEntry> snapshot)
    {
        if (_disposed || _owner.IsDisposed)
        {
            return;
        }

        if (_owner.IsHandleCreated && _owner.InvokeRequired)
        {
            RecordLatestSnapshotSequence(snapshot.Sequence);
            try
            {
                _owner.BeginInvoke(new Action(() => ApplySnapshot(snapshot)));
            }
            catch (InvalidOperationException)
            {
                // Owner teardown raced the background ping completion.
            }
            return;
        }

        RecordLatestSnapshotSequence(snapshot.Sequence);
        ApplySnapshot(snapshot);
    }

    private void ApplySnapshot(ReachabilitySnapshot<TEntry> snapshot)
    {
        if (!_disposed && snapshot.Sequence >= Volatile.Read(ref _latestSnapshotSequence))
        {
            _panel.UpdateSnapshot(snapshot);
        }
    }

    private void RecordLatestSnapshotSequence(long sequence)
    {
        long observed = Volatile.Read(ref _latestSnapshotSequence);
        while (sequence > observed)
        {
            long prior = Interlocked.CompareExchange(ref _latestSnapshotSequence, sequence, observed);
            if (prior == observed)
            {
                return;
            }

            observed = prior;
        }
    }

    // Subclass hook for extra owned resources (Copy's inventory poll). Runs
    // before the panel/tab/monitor are disposed.
    protected virtual void OnDisposing()
    {
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _open = false;
        OnDisposing();
        _dock?.Unregister(this);
        _panel.SelectionRequested -= OnSelectionRequested;
        _tab.ToggleRequested -= OnToggleRequested;
        _owner.HandleCreated -= OnOwnerStateChanged;
        _owner.Shown -= OnOwnerStateChanged;
        _owner.LocationChanged -= OnOwnerGeometryChanged;
        _owner.SizeChanged -= OnOwnerGeometryChanged;
        _owner.DpiChanged -= OnOwnerGeometryChanged;
        _owner.Resize -= OnOwnerStateChanged;
        _owner.VisibleChanged -= OnOwnerStateChanged;
        _owner.FormClosing -= OnOwnerFormClosing;
        _monitor.Dispose();
        _panel.Dispose();
        _tab.Dispose();
    }
}
