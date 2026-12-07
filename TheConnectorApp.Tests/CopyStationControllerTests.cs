using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp;
using TheConnectorApp.CopyStations;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class CopyStationControllerTests
{
    private static CopyStationEntry Station(string name, string ip) =>
        new("SGU", "St. George, UT", "Copy station", name, ip, "VNC");

    [StaFact(Timeout = 10_000)]
    public void Toggle_OpensFreshMonitorAndSecondToggleCloses()
    {
        using var owner = CreateVisibleOwner();
        var panel = new FakeCopyPanel();
        var tab = new FakeTab();
        using var controller = Create(owner, panel, tab, inventory: null);
        controller.UpdateInventory([Station("c1", "10.0.0.1")]);

        tab.Raise();

        Assert.True(controller.IsOpen);
        Assert.True(controller.IsMonitoring);
        Assert.True(panel.Visible);
        Assert.Equal(FleetReachabilityStatus.Unknown, panel.LastSnapshot.Rows[0].Status);

        tab.Raise();

        Assert.False(controller.IsOpen);
        Assert.False(controller.IsMonitoring);
        Assert.False(panel.Visible);
    }

    [StaFact(Timeout = 10_000)]
    public void OpeningCopy_ClosesFleetSharingTheCoordinator()
    {
        using var owner = CreateVisibleOwner();
        var dock = new CompanionDockCoordinator();
        using var fleet = new FleetTrackerController(owner, new FakeFleetPanel(), new FakeTab(), new NeverProbe(), new FakeTimeProvider(), new ExactJitter(), dock);
        using var copy = Create(owner, new FakeCopyPanel(), new FakeTab(), inventory: null, dock);

        fleet.Toggle();
        copy.Toggle();

        Assert.True(copy.IsOpen);
        Assert.False(fleet.IsOpen);
        Assert.Equal(1, copy.TabSlot);
    }

    [StaFact(Timeout = 10_000)]
    public void InventoryPublish_UpdatesMonitorAndClearsUnavailable()
    {
        using var owner = CreateVisibleOwner();
        var panel = new FakeCopyPanel();
        var inventory = new CopyStationInventoryService(
            resolvePath: () => @"C:\r\copy_station_info.csv",
            postToUi: action => { action(); return true; },
            load: _ => [Station("c1", "10.0.0.1"), Station("c2", "10.0.0.2")],
            stat: path => new CsvSignature(path, DateTime.UnixEpoch, 1));
        using var controller = Create(owner, panel, new FakeTab(), inventory);
        Assert.True(panel.Unavailable);

        inventory.TickNow();

        Assert.False(panel.Unavailable);
        Assert.True(controller.ContainsEntry(inventory.Current[0]));

        controller.Toggle();
        Assert.Equal(2, panel.LastSnapshot.Rows.Count);
        controller.Toggle();
    }

    [StaFact(Timeout = 10_000)]
    public void ContainsEntry_RejectsRowNotInCurrentInventory()
    {
        using var owner = CreateVisibleOwner();
        using var controller = Create(owner, new FakeCopyPanel(), new FakeTab(), inventory: null);
        var live = Station("c1", "10.0.0.1");
        controller.UpdateInventory([live]);
        controller.Toggle(); // open so the monitor holds a snapshot of these objects
        try
        {
            Assert.True(controller.ContainsEntry(live));
            Assert.False(controller.ContainsEntry(Station("c1", "10.0.0.1"))); // equal data, different object = stale
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 10_000)]
    public void PanelSelection_ForwardsTheSameEntryObject()
    {
        using var owner = CreateVisibleOwner();
        var panel = new FakeCopyPanel();
        using var controller = Create(owner, panel, new FakeTab(), inventory: null);
        var entry = Station("c1", "10.0.0.1");
        CopyStationEntry? selected = null;
        controller.SelectionRequested += candidate => selected = candidate;

        panel.Raise(entry);

        Assert.Same(entry, selected);
    }

    [StaFact(Timeout = 10_000)]
    public void Dispose_DisposesInventoryPanelAndTabOnce()
    {
        using var owner = CreateVisibleOwner();
        var panel = new FakeCopyPanel();
        var tab = new FakeTab();
        var inventory = new CopyStationInventoryService(
            resolvePath: () => @"C:\r\copy_station_info.csv",
            postToUi: action => { action(); return true; },
            load: _ => [Station("c1", "10.0.0.1")],
            stat: path => new CsvSignature(path, DateTime.UnixEpoch, 1));
        var controller = Create(owner, panel, tab, inventory);

        controller.Dispose();
        controller.Dispose();

        Assert.Equal(1, panel.DisposeCalls);
        Assert.Equal(1, tab.DisposeCalls);
        Assert.False(controller.IsMonitoring);
        inventory.TickNow(); // disposed service: must be a no-op, not a throw
        Assert.False(inventory.HasSnapshot);
    }

    private static Form CreateVisibleOwner()
    {
        var owner = new Form
        {
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(100, 100, 500, 400),
            ShowInTaskbar = true
        };
        owner.Show();
        return owner;
    }

    private static CopyStationController Create(
        Form owner, ICopyStationPanel panel, IFleetTrackerToggleTab tab,
        CopyStationInventoryService? inventory, CompanionDockCoordinator? dock = null) =>
        new(owner, panel, tab, new NeverProbe(), new FakeTimeProvider(), new ExactJitter(), dock, inventory);

    private sealed class ExactJitter : IFleetJitter
    {
        public TimeSpan Apply(TimeSpan baseDelay) => baseDelay;
    }

    private sealed class NeverProbe : IFleetPingProbe
    {
        public Task<FleetPingReply> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                .ContinueWith(_ => new FleetPingReply(false, 0), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private sealed class FakeCopyPanel : ICopyStationPanel
    {
        public event Action<CopyStationEntry>? SelectionRequested;
        public bool Visible { get; private set; }
        public bool Unavailable { get; private set; }
        public int DisposeCalls { get; private set; }
        public ReachabilitySnapshot<CopyStationEntry> LastSnapshot { get; private set; } = ReachabilitySnapshot<CopyStationEntry>.Empty;
        public int GetPreferredWidth(int dpi) => FleetTrackerViewLayout.Scale(420, dpi);
        public int GetMinimumWidth(int dpi) => FleetTrackerViewLayout.Scale(240, dpi);
        public void UpdateSnapshot(ReachabilitySnapshot<CopyStationEntry> snapshot) => LastSnapshot = snapshot;
        public void SetInventoryUnavailable(bool unavailable) => Unavailable = unavailable;
        public void ShowOwned(Form owner) => Visible = true;
        public void SetDockBounds(Rectangle bounds, bool raiseToTop) => Visible = true;
        public void HidePanel() => Visible = false;
        public void ClearSelectionHighlight() { }
        public void Raise(CopyStationEntry entry) => SelectionRequested?.Invoke(entry);
        public void Dispose() { DisposeCalls++; Visible = false; }
    }

    private sealed class FakeFleetPanel : IFleetTrackerPanel
    {
        public event Action<TailEntry>? SelectionRequested;
        public bool Visible { get; private set; }
        public int GetPreferredWidth(int dpi) => FleetTrackerViewLayout.Scale(300, dpi);
        public int GetMinimumWidth(int dpi) => FleetTrackerViewLayout.Scale(240, dpi);
        public void UpdateSnapshot(FleetMonitorSnapshot snapshot) { }
        public void ShowOwned(Form owner) => Visible = true;
        public void SetDockBounds(Rectangle bounds, bool raiseToTop) => Visible = true;
        public void HidePanel() => Visible = false;
        public void ClearSelectionHighlight() { }
        public void Raise(TailEntry entry) => SelectionRequested?.Invoke(entry);
        public void Dispose() => Visible = false;
    }

    private sealed class FakeTab : IFleetTrackerToggleTab
    {
        public event Action? ToggleRequested;
        public bool Visible { get; private set; }
        public int DisposeCalls { get; private set; }
        public void SetDockState(Rectangle bounds, bool open, bool available, FleetTrackerDockSide side) { }
        public void ShowOwned(Form owner) => Visible = true;
        public void HideTab() => Visible = false;
        public void Raise() => ToggleRequested?.Invoke();
        public void Dispose() { DisposeCalls++; Visible = false; }
    }
}
