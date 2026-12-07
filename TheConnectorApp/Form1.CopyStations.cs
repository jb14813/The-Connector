using TheConnectorApp.CopyStations;
using TheConnectorApp.Services;

namespace TheConnectorApp;

// 2026-09-09 (v7.10.0): what kind of row a tab's current selection came from.
// Drives Quick Link visibility AND which credentials Connect/RDP/VNC use, so it
// replaces v7.9.2's single boolean (spec section 6).
internal enum TabSelectionKind
{
    Aircraft,
    Copy,
    // 2026-09-10 (v7.11.9): a Copy row whose Remote Access is SSH. The station
    // has no VNC server; everything else is the same as Copy.
    CopySshOnly
}

public partial class Form1
{
    // Parallel to _tabOverrideEntries / _tabSelectedCsvEntries: one entry per tab.
    private readonly List<TabSelectionKind> _tabSelectionKinds = new();

    // The single switch consulted by UpdateQuickLinkButtons, StartRdpFlow,
    // StartSshFlow and VncButton_Click.
    private bool ActiveTabIsCopy =>
        _activeTabIndex >= 0
        && _activeTabIndex < _tabSelectionKinds.Count
        && _tabSelectionKinds[_activeTabIndex] is TabSelectionKind.Copy or TabSelectionKind.CopySshOnly;

    // 2026-09-10 (v7.11.9): the active Copy tab came from a Remote Access SSH
    // row, whose station has no VNC.
    private bool ActiveTabIsSshOnlyCopy =>
        _activeTabIndex >= 0
        && _activeTabIndex < _tabSelectionKinds.Count
        && _tabSelectionKinds[_activeTabIndex] == TabSelectionKind.CopySshOnly;

    private void SetActiveTabSelectionKind(TabSelectionKind kind)
    {
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabSelectionKinds.Count)
        {
            _tabSelectionKinds[_activeTabIndex] = kind;
            // 2026-09-11 (v8.0.1): the tab's connection needs this too, to start
            // VNC on Connect where the Copy tab's direct VNC button reaches it.
            // Both Copy kinds count: the owner chose one rule for all stations.
            if (TryGetActiveContext(out var context))
                context.IsCopyStation = kind != TabSelectionKind.Aircraft;
        }
    }

    // 2026-09-10 (v7.11.0): on a Copy tab VNC moves into the slot the hidden
    // Router button leaves free, right after the action button. Aircraft tabs
    // put it back in its own column, which SFCS-Reboot shares one row below
    // (both x = 265 in the Designer), so both positions come from controls the
    // Designer placed and stay exact at every DPI.
    // v7.11.8: Shell follows VNC into the hidden FTP button's slot; aircraft
    // tabs put it back in its own column, which Reboot shares one row below
    // (both x = 435 in the Designer).
    private void PlaceCopyTabButtons()
    {
        vncButton.Left = ActiveTabIsCopy ? routerButton.Left : sfcsRebootButton.Left;
        shellButton.Left = ActiveTabIsCopy ? ftpButton.Left : rebootButton.Left;
    }

    // v7.9.2: one coordinator for both side tabs (Fleet slot 0, Copy slot 1);
    // created before either controller so registration order is fixed.
    private CompanionDockCoordinator? _companionDock;
    private CopyStationController? _copyStationController;

    private void InitializeCompanionDock() => _companionDock = new CompanionDockCoordinator();

    private void InitializeCopyStations()
    {
        _copyStationController = new CopyStationController(this, _companionDock, SynchronizationContext.Current);
        _copyStationController.SelectionRequested += OnCopySelectionRequested;
        // ToggleRequested left unsubscribed: the base controller toggles itself.
        // 2026-09-09 (v7.9.3): the inventory poll is NOT started here. This runs
        // before LoadSettings() applies the saved CsvPath override, so an
        // immediate first tick resolved the exe-adjacent Reports folder (absent
        // on an installed copy) and the panel stayed "report unavailable" until
        // the 60 s retry. StartCopyInventory() runs after LoadSettings instead.
    }

    private void StartCopyInventory() => _copyStationController?.StartInventory();

    private void OnCopySelectionRequested(CopyStationEntry entry) => ApplyCopySelectionEntry(entry);

    // Report root moved (Settings picker / browse): stat the new sibling now
    // instead of waiting for the 60 s poll (spec §6.3).
    private void RefreshCopyInventoryNow() => _copyStationController?.RequestInventoryRefresh();

    // Spec §8.2. Mirrors ApplyFleetSelectionEntry: stale check, IP collision,
    // lock check, then the SAME standard selection call Fleet uses
    // (TrySelectCsvTailEntry) with a per-selection TailEntry whose empty serial
    // takes the Penta route (Windows seed; the RDP-vs-SSH race decides).
    // 2026-09-09 (v7.9.4): replaces the tail-override commit used by v7.9.2/3,
    // which showed the "custom" edit boxes instead of a normal selection.
    // SelectionSource.Copy makes the policy collide by IP only, never by the
    // shared visible text (two SGU copy stations must open as distinct tabs).
    internal bool ApplyCopySelectionEntry(CopyStationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_copyStationController is null || !_copyStationController.ContainsEntry(entry))
        {
            statusLabel.Text = "Copy selection not found";
            statusLabel.ForeColor = Color.DarkRed;
            AssistantLogger.Warn("Copy selection rejected because its inventory row is stale.");
            _copyStationController?.ClearSelectionHighlight();
            return false;
        }

        int collidingTab = FindTabByTargetIp(entry.Ip);
        if (collidingTab >= 0)
        {
            SwitchTab(collidingTab);
            Activate();
            return true;
        }

        if (ActiveContext.IsSelectionLocked)
        {
            if (_activeTabIndex >= 0
                && _activeTabIndex < _tabSelectedCsvEntries.Count
                && _tabSelectedCsvEntries[_activeTabIndex] is { } current
                && string.Equals(current.Tail, entry.VisibleIdentifier, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.Ip, entry.Ip, StringComparison.OrdinalIgnoreCase))
            {
                return true; // locked on this very device: no-op success
            }

            statusLabel.Text = "Copy selection ignored because the active tab is busy.";
            statusLabel.ForeColor = Color.DarkOrange;
            AssistantLogger.Warn("Copy selection ignored because the active tab is locked.");
            return false;
        }

        // The standard tail input: tail text, EMPTY serial (Penta route), IP.
        // Category carries the device type for display only.
        var synth = new TailEntry(entry.VisibleIdentifier, string.Empty, entry.Ip, entry.DeviceType);

        // Gate BEFORE the selection: it raises state/UI refreshes that call
        // UpdateQuickLinkButtons while it runs (spec §8.1 ordering rule).
        // v7.11.9: a Remote Access SSH row opens as an SSH-only Copy tab (no VNC).
        SetActiveTabSelectionKind(entry.IsSshOnly ? TabSelectionKind.CopySshOnly : TabSelectionKind.Copy);
        bool accepted;
        try
        {
            accepted = TrySelectCsvTailEntry(synth, SelectionSource.Copy);
        }
        catch
        {
            SetActiveTabSelectionKind(TabSelectionKind.Aircraft);
            throw;
        }

        if (!accepted)
        {
            SetActiveTabSelectionKind(TabSelectionKind.Aircraft);
            return false;
        }

        // Paint the hidden state even if no intermediate refresh fired, then
        // bring the Connector forward so Ping is the next click (smoke feedback).
        UpdateQuickLinkButtons(_currentTailEntry is not null);
        Activate();
        return true;
    }
}
