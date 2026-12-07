using TheConnectorApp.Services;

namespace TheConnectorApp.CopyStations;

// The Copy companion: generic controller bound to CopyStationEntry, the
// grouped panel, the "C" tab (slot 1), inventory-order monitor, and its own
// CSV poll. Closing the panel stops only this monitor (spec §7.1).
internal sealed class CopyStationController : CompanionController<CopyStationEntry>
{
    private readonly ICopyStationPanel _copyPanel;
    private readonly CopyStationInventoryService? _inventory;

    public CopyStationController(Form owner, CompanionDockCoordinator? dock, SynchronizationContext? ui)
        : this(
            owner,
            new CopyStationForm(),
            new FleetTrackerTabForm("Copy", "Copy"), // label/tooltip "Copy"; v7.11.5: the strip shows the word vertically
            new SystemFleetPingProbe(),
            TimeProvider.System,
            new RandomFleetJitter(),
            dock,
            new CopyStationInventoryService(ResolveCopyCsvPath, PostVia(ui)))
    {
    }

    internal CopyStationController(
        Form owner,
        ICopyStationPanel panel,
        IFleetTrackerToggleTab tab,
        IFleetPingProbe probe,
        TimeProvider clock,
        IFleetJitter jitter,
        CompanionDockCoordinator? dock,
        CopyStationInventoryService? inventory)
        : base(
            owner,
            panel,
            tab,
            publish => new ReachabilityMonitor<CopyStationEntry>(
                probe, clock, jitter, static entry => entry.Ip, ReachabilityRowOrder.InventoryOrder, publish),
            dock,
            "Copy")
    {
        _copyPanel = panel;
        _inventory = inventory;
        _copyPanel.SetInventoryUnavailable(true); // until the first good snapshot
        if (_inventory is not null)
        {
            _inventory.SnapshotPublished += OnInventoryPublished;
        }
    }

    public void StartInventory() => _inventory?.Start();

    public void RequestInventoryRefresh() => _inventory?.RequestRefresh();

    // Double-click revalidation (spec §8.2 step 1): the row must be the very
    // object in the monitor's current inventory. An inventory reload replaces
    // the objects, so a click on a row from the previous file is rejected.
    public bool ContainsEntry(CopyStationEntry entry)
    {
        if (IsDisposed || entry is null) return false;
        foreach (var row in MonitorCore.CurrentSnapshot.Rows)
        {
            if (ReferenceEquals(row.Entry, entry)) return true;
        }

        // Closed panel: the monitor has no snapshot, fall back to the inventory service.
        return _inventory is not null && _inventory.Current.Any(candidate => ReferenceEquals(candidate, entry));
    }

    private void OnInventoryPublished(IReadOnlyList<CopyStationEntry> entries)
    {
        if (IsDisposed) return;
        UpdateInventory(entries);           // reconciles targets; unchanged IPs keep their state
        _copyPanel.SetInventoryUnavailable(false);
    }

    protected override void OnDisposing()
    {
        if (_inventory is not null)
        {
            _inventory.SnapshotPublished -= OnInventoryPublished;
            _inventory.Dispose();
        }
    }

    // A null CopyCsvPath (aircraft path has no parent directory) throws here;
    // CsvRefreshService.SafeResolve turns the throw into "no path this tick",
    // so the panel stays in the unavailable state (spec §6.1, §11).
    private static string ResolveCopyCsvPath() =>
        AppPaths.CopyCsvPath
        ?? throw new InvalidOperationException("Aircraft report path has no parent directory; Copy inventory unavailable.");

    // SyncContext.Post never throws on a destroyed handle (house convention,
    // see Form1.CreateCsvRefreshService); returns false when nothing was queued
    // so the refresh engine re-opens its pipeline instead of wedging.
    private static Func<Action, bool> PostVia(SynchronizationContext? ui) => action =>
    {
        if (ui is null) return false;
        ui.Post(_ =>
        {
            try { action(); }
            catch (Exception ex) { AssistantLogger.Error("Copy inventory apply failed", ex); }
        }, null);
        return true;
    };
}
