namespace TheConnectorApp;

public partial class Form1
{
    private FleetTrackerController? _fleetTrackerController;

    private void OnFleetToggleRequested() => _fleetTrackerController?.Toggle();

    private void InitializeFleetTracker()
    {
        // v7.9.2: shares the dock coordinator with Copy (slot 0 = Fleet).
        _fleetTrackerController = new FleetTrackerController(this, _companionDock);
        _fleetTrackerController.SelectionRequested += OnFleetSelectionRequested;
        _fleetTrackerController.ToggleRequested += OnFleetToggleRequested;
    }

    private void PublishFleetInventorySnapshot()
    {
        _fleetTrackerController?.UpdateInventory(Array.AsReadOnly(_allEntries.ToArray()));
    }

    // Connector successes are shared with BOTH open monitors (spec §7.2);
    // failures are never shared.
    private void OnPingReplyObservedGlobal(string ip, long latencyMs)
    {
        _fleetTrackerController?.ObserveOnline(ip, latencyMs);
        _copyStationController?.ObserveOnline(ip, latencyMs);
    }

    private void ClearFleetTrackerSelectionHighlight()
    {
        _fleetTrackerController?.ClearSelectionHighlight();
        _copyStationController?.ClearSelectionHighlight(); // same tab-switch trigger (spec §5.2)
    }
}
