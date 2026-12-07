using System;
using System.Drawing;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class CompanionDockCoordinatorTests
{
    [StaFact(Timeout = 10_000)]
    public void TwoControllers_GetStableSlotsAndDistinctTabBounds()
    {
        using var owner = CreateVisibleOwner();
        var dock = new CompanionDockCoordinator();
        var fleetTab = new RecordingTab();
        var copyTab = new RecordingTab();
        using var fleet = Create(owner, new FakePanel(), fleetTab, dock);
        using var copy = Create(owner, new FakePanel(), copyTab, dock);

        Assert.Equal(0, fleet.TabSlot);
        Assert.Equal(1, copy.TabSlot);
        Assert.Equal(2, dock.RegisteredCount);
        Assert.Equal(fleetTab.LastBounds.X, copyTab.LastBounds.X);
        Assert.True(copyTab.LastBounds.Y > fleetTab.LastBounds.Bottom);
        Assert.False(fleetTab.LastBounds.IntersectsWith(copyTab.LastBounds));
    }

    [StaFact(Timeout = 10_000)]
    public void OpeningOneCompanion_ClosesTheOther()
    {
        using var owner = CreateVisibleOwner();
        var dock = new CompanionDockCoordinator();
        using var fleet = Create(owner, new FakePanel(), new RecordingTab(), dock);
        using var copy = Create(owner, new FakePanel(), new RecordingTab(), dock);

        fleet.Toggle();
        Assert.True(fleet.IsOpen);

        copy.Toggle();
        Assert.True(copy.IsOpen);
        Assert.False(fleet.IsOpen);
        Assert.False(fleet.IsMonitoring);

        fleet.Toggle();
        Assert.True(fleet.IsOpen);
        Assert.False(copy.IsOpen);
    }

    [StaFact(Timeout = 10_000)]
    public void ClosingActivePanel_LeavesBothTabsVisible()
    {
        using var owner = CreateVisibleOwner();
        var dock = new CompanionDockCoordinator();
        var fleetTab = new RecordingTab();
        var copyTab = new RecordingTab();
        using var fleet = Create(owner, new FakePanel(), fleetTab, dock);
        using var copy = Create(owner, new FakePanel(), copyTab, dock);

        copy.Toggle();
        copy.Toggle();

        Assert.False(copy.IsOpen);
        Assert.True(fleetTab.Visible);
        Assert.True(copyTab.Visible);
    }

    [StaFact(Timeout = 10_000)]
    public void Dispose_UnregistersFromCoordinator()
    {
        using var owner = CreateVisibleOwner();
        var dock = new CompanionDockCoordinator();
        var fleet = Create(owner, new FakePanel(), new RecordingTab(), dock);
        fleet.Dispose();
        Assert.Equal(0, dock.RegisteredCount);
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

    private static FleetTrackerController Create(Form owner, FakePanel panel, RecordingTab tab, CompanionDockCoordinator dock) =>
        new(owner, panel, tab, new NeverProbe(), new FakeTimeProvider(), new ExactJitter(), dock);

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

    private sealed class FakePanel : IFleetTrackerPanel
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

    private sealed class RecordingTab : IFleetTrackerToggleTab
    {
        public event Action? ToggleRequested;
        public bool Visible { get; private set; }
        public Rectangle LastBounds { get; private set; }
        public void SetDockState(Rectangle bounds, bool open, bool available, FleetTrackerDockSide side) => LastBounds = bounds;
        public void ShowOwned(Form owner) => Visible = true;
        public void HideTab() => Visible = false;
        public void Raise() => ToggleRequested?.Invoke();
        public void Dispose() => Visible = false;
    }
}
