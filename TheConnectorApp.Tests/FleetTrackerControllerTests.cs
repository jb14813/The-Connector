using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class FleetTrackerControllerTests
{
    [StaFact(Timeout = 10_000)]
    public void ExplicitToggle_OpensFreshMonitorAndSecondToggleClosesIt()
    {
        using var owner = CreateVisibleOwner();
        var view = new FakeFleetPanel();
        var tab = new FakeFleetToggleTab();
        using var controller = CreateController(owner, view, tab);
        controller.UpdateInventory([new TailEntry("N100AA", "SN-100", "10.0.0.1", "Terminal")]);

        tab.RaiseToggle();

        Assert.True(controller.IsOpen);
        Assert.True(controller.IsMonitoring);
        Assert.Equal(1, view.ShowCalls);
        Assert.True(view.Visible);
        Assert.True(tab.Visible);
        Assert.True(tab.LastOpen);
        Assert.Equal(FleetReachabilityStatus.Unknown, view.LastSnapshot.Rows[0].Status);

        tab.RaiseToggle();

        Assert.False(controller.IsOpen);
        Assert.False(controller.IsMonitoring);
        Assert.False(view.Visible);
        Assert.False(tab.LastOpen);
    }

    [StaFact(Timeout = 10_000)]
    public void OwnerHiddenAndRestored_HidesViewsButKeepsLogicalOpenMonitorRunning()
    {
        using var owner = CreateVisibleOwner();
        var view = new FakeFleetPanel();
        var tab = new FakeFleetToggleTab();
        using var controller = CreateController(owner, view, tab);
        controller.UpdateInventory([new TailEntry("N100AA", "SN-100", "10.0.0.1", "Terminal")]);
        controller.Toggle();

        owner.WindowState = FormWindowState.Minimized;
        controller.UpdateForOwnerState();

        Assert.True(controller.IsOpen);
        Assert.True(controller.IsMonitoring);
        Assert.False(view.Visible);
        Assert.False(tab.Visible);

        owner.WindowState = FormWindowState.Normal;
        controller.UpdateForOwnerState();

        Assert.True(controller.IsOpen);
        Assert.True(controller.IsMonitoring);
        Assert.True(view.Visible);
        Assert.True(tab.Visible);
        Assert.True(tab.LastOpen);
    }

    [StaFact(Timeout = 10_000)]
    public void ClosedFleet_RemainsClosedAcrossOwnerHideAndRestore()
    {
        using var owner = CreateVisibleOwner();
        var view = new FakeFleetPanel();
        var tab = new FakeFleetToggleTab();
        using var controller = CreateController(owner, view, tab);

        owner.WindowState = FormWindowState.Minimized;
        controller.UpdateForOwnerState();
        owner.WindowState = FormWindowState.Normal;
        controller.UpdateForOwnerState();

        Assert.False(controller.IsOpen);
        Assert.False(controller.IsMonitoring);
        Assert.False(view.Visible);
        Assert.True(tab.Visible);
        Assert.False(tab.LastOpen);
    }

    [StaFact(Timeout = 10_000)]
    public void Dispose_StopsMonitorAndDisposesBothOwnedViewsOnce()
    {
        using var owner = CreateVisibleOwner();
        var view = new FakeFleetPanel();
        var tab = new FakeFleetToggleTab();
        var controller = CreateController(owner, view, tab);
        controller.Toggle();

        controller.Dispose();
        controller.Dispose();

        Assert.False(controller.IsMonitoring);
        Assert.Equal(1, view.DisposeCalls);
        Assert.Equal(1, tab.DisposeCalls);
    }

    [StaFact(Timeout = 10_000)]
    public void PanelSelection_ForwardsCurrentTailEntryWithoutSerialization()
    {
        using var owner = CreateVisibleOwner();
        var view = new FakeFleetPanel();
        var tab = new FakeFleetToggleTab();
        using var controller = CreateController(owner, view, tab);
        var entry = new TailEntry("N100AA", "SN-100", "10.0.0.1", "Terminal");
        TailEntry? selected = null;
        controller.SelectionRequested += candidate => selected = candidate;

        view.RaiseSelection(entry);

        Assert.Same(entry, selected);
    }

    [StaFact(Timeout = 10_000)]
    public void NewerUiSnapshot_CannotBeOverwrittenByOlderQueuedSnapshot()
    {
        using var owner = CreateVisibleOwner();
        var view = new FakeFleetPanel();
        var tab = new FakeFleetToggleTab();
        using var controller = CreateController(owner, view, tab);
        var oldSnapshot = Snapshot("OLD", sequence: 1);
        var newSnapshot = Snapshot("NEW", sequence: 2);

        Task.Run(() => InvokePublish(controller, oldSnapshot)).GetAwaiter().GetResult();
        InvokePublish(controller, newSnapshot);
        Assert.Equal("NEW", Assert.Single(view.LastSnapshot.Rows).Entry.Tail);

        Application.DoEvents();

        Assert.Equal("NEW", Assert.Single(view.LastSnapshot.Rows).Entry.Tail);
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

    private static FleetTrackerController CreateController(
        Form owner,
        FakeFleetPanel view,
        FakeFleetToggleTab tab) =>
        new(
            owner,
            view,
            tab,
            new NeverCompletingFleetProbe(),
            new FakeTimeProvider(),
            new ExactJitter());

    private static FleetMonitorSnapshot Snapshot(string tail, long sequence) =>
        new(
        [
            new FleetRowSnapshot(
                new TailEntry(tail, $"SN-{tail}", "10.0.0.1", "Terminal"),
                FleetReachabilityStatus.Unknown,
                FleetReachabilityStatus.Unknown,
                null)
        ],
        sequence);

    private static void InvokePublish(
        FleetTrackerController controller,
        FleetMonitorSnapshot snapshot) =>
        typeof(FleetTrackerController)
            .GetMethod("PublishSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(controller, [snapshot]);

    private sealed class ExactJitter : IFleetJitter
    {
        public TimeSpan Apply(TimeSpan baseDelay) => baseDelay;
    }

    private sealed class NeverCompletingFleetProbe : IFleetPingProbe
    {
        public Task<FleetPingReply> PingAsync(
            IPAddress address,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                .ContinueWith(
                    _ => new FleetPingReply(false, 0),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
    }

    private sealed class FakeFleetPanel : IFleetTrackerPanel
    {
        public event Action<TailEntry>? SelectionRequested;
        public bool Visible { get; private set; }
        public int ShowCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public FleetMonitorSnapshot LastSnapshot { get; private set; } = FleetMonitorSnapshot.Empty;

        public int GetPreferredWidth(int dpi) => FleetTrackerViewLayout.Scale(300, dpi);
        public int GetMinimumWidth(int dpi) => FleetTrackerViewLayout.Scale(300, dpi);
        public void UpdateSnapshot(FleetMonitorSnapshot snapshot) => LastSnapshot = snapshot;
        public void ShowOwned(Form owner)
        {
            ShowCalls++;
            Visible = true;
        }
        public void SetDockBounds(Rectangle bounds, bool raiseToTop) => Visible = true;
        public void HidePanel() => Visible = false;
        public void ClearSelectionHighlight() { }
        public void RaiseSelection(TailEntry entry) => SelectionRequested?.Invoke(entry);
        public void Dispose()
        {
            DisposeCalls++;
            Visible = false;
        }
    }

    private sealed class FakeFleetToggleTab : IFleetTrackerToggleTab
    {
        public event Action? ToggleRequested;
        public bool Visible { get; private set; }
        public bool LastOpen { get; private set; }
        public int DisposeCalls { get; private set; }

        public void SetDockState(Rectangle bounds, bool open, bool available, FleetTrackerDockSide side)
        {
            LastOpen = open;
        }

        public void ShowOwned(Form owner) => Visible = true;
        public void HideTab() => Visible = false;
        public void RaiseToggle() => ToggleRequested?.Invoke();
        public void Dispose()
        {
            DisposeCalls++;
            Visible = false;
        }
    }
}
