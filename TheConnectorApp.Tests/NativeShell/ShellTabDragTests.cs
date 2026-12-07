using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TheConnectorApp.NativeShell;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection(CredentialStoreTestCollection.Name)]
public class ShellTabDragTests(Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<IsolatedRdpTrackingFixture>
{
    [WinFormsFact]
    public async Task DropFixtureExposesItsTargetAfterTestOwnedTopmostOcclusion()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        source.AddSessionTab();
        await Open(transport, 2);
        var page = source.TabHost.TabPages[0];
        source.TopMost = false; // Reproduce the former fixture's normal-window target.
        using var occluder = new Form { TopMost = true, StartPosition = FormStartPosition.Manual, Bounds = source.Bounds };
        ShowWindow(occluder);
        Drop(source, Begin(source, 0)!, new Point(350, 12));
        Assert.Same(page, source.TabHost.TabPages[1]);
        Finish(source, default);
    }

    [WinFormsFact]
    public async Task ActualObscuredShellStripRejectsDropWithoutPromotingCoveredTarget()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        using var peer = new ShellWindow(source.Group);
        ShowWindow(peer);
        var page = source.TabHost.SelectedTab;
        using var occluder = new Form { Size = peer.Size };
        ShowWindow(occluder);
        var point = peer.TabStrip.PointToScreen(new Point(60, 12));
        AssertRoot(occluder, point);
        Assert.Equal(DragDropEffects.None, RouteDrop(peer, Begin(source, 0)!, point));
        Assert.Same(page, source.TabHost.SelectedTab);
        Assert.Equal(0, peer.TabHost.TabCount);
        Assert.False(source.IsDisposed);
        AssertRoot(occluder, point); // A rejected target did not promote itself.
        Finish(source, default);
    }

    [WinFormsFact]
    public async Task RealDropRoutesAtEachAvailableMonitorCenter()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        source.AddSessionTab();
        await Open(transport, 2);
        var page = source.TabHost.TabPages[0];
        foreach (var screen in Screen.AllScreens)
        {
            source.Location = new Point(screen.WorkingArea.X + (screen.WorkingArea.Width - source.Width) / 2,
                screen.WorkingArea.Y + (screen.WorkingArea.Height - source.Height) / 2);
            Drop(source, Begin(source, 0)!, new Point(350, 12));
            Assert.Same(page, source.TabHost.TabPages[1]);
            Finish(source, default);
            Drop(source, Begin(source, 1)!, new Point(40, 12));
            Assert.Same(page, source.TabHost.TabPages[0]);
            Finish(source, default);
        }
    }

    // Routing must move the original page/channel, not merely advertise a drop effect.
    [WinFormsFact]
    public async Task RealStripDropReordersAndMergesWithoutOpeningAnotherChannel()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        source.AddSessionTab();
        await Open(transport, 2);
        var page = source.TabHost.TabPages[0];
        var data = Begin(source, 0);
        Assert.NotNull(data);
        Drop(source, data, new Point(350, 12));
        Assert.Same(page, source.TabHost.TabPages[1]);
        Drop(source, data, new Point(40, 12)); // A completed drop consumes its token, even on the same host.
        Assert.Same(page, source.TabHost.TabPages[1]);
        Finish(source, new Point(350, 12));
        using var peer = new ShellWindow(source.Group);
        ShowWindow(peer);
        data = Begin(source, 1);
        Drop(peer, data!, new Point(60, 12));
        Assert.Same(page, peer.TabHost.SelectedTab);
        Finish(source, default);
        Assert.Equal(2, transport.OpenCalls);
        Assert.All(transport.Channels, channel => Assert.Equal(0, channel.DisposeCount));
    }

    [WinFormsFact]
    public async Task OutsideReleaseDetachesThenLastTabMergesWithOneOwnerAndSharedCapacity()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        source.AddSessionTab();
        await Open(transport, 2);
        source.AddSessionTab();
        await Open(transport, 3);
        var page = source.TabHost.TabPages[0];
        var tab = (ShellSessionTab)page.Tag!;
        var session = tab.Session;
        var handle = tab.View.Handle;
        var data = Begin(source, 0)!;
        Assert.Single(data.GetFormats(false));
        Assert.IsType<string>(data.GetData(data.GetFormats(false)[0], false));
        Release(source, new Point(-30000, -30000));
        using var peer = tab.Host;
        Assert.NotSame(source, peer);
        Assert.Same(page, peer.TabHost.SelectedTab);
        Assert.Same(session, tab.Session);
        Assert.Equal(handle, tab.View.Handle);
        Assert.True(Screen.FromControl(peer).WorkingArea.Contains(peer.Bounds));
        Assert.False(source.TabStrip.PlusEnabled);
        Assert.False(peer.TabStrip.PlusEnabled);
        source.AddSessionTab();
        peer.AddSessionTab();
        Assert.Equal(3, transport.OpenCalls);
        var returnData = Begin(peer, 0)!;
        Drop(source, returnData, new Point(40, 12));
        Assert.True(peer.IsDisposed);
        Assert.Equal(3, source.TabHost.TabCount);
        Assert.Same(source, tab.Host);
        Assert.Same(page, source.TabHost.TabPages[0]);
        Assert.Equal(handle, tab.View.Handle);
        Drop(source, returnData, new Point(350, 12)); // consumed/stale token must not move again
        Assert.Same(page, source.TabHost.TabPages[0]);
        Assert.Equal(3, transport.OpenCalls);
        Assert.All(transport.Channels, channel => Assert.Equal(0, channel.DisposeCount));
    }

    [WinFormsFact]
    public async Task LoneTabOutsideReleaseRepositionsExistingWindowAndCanceledDragDoesNot()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        var page = source.TabHost.SelectedTab;
        var original = source.Bounds;
        Begin(source, 0);
        Query(source, escape: true);
        Release(source, new Point(-30000, -30000));
        Assert.Equal(original, source.Bounds);
        Begin(source, 0);
        Release(source, new Point(-30000, -30000));
        Assert.Same(source, ((ShellSessionTab)page!.Tag!).Host);
        Assert.Same(page, source.TabHost.SelectedTab);
        Assert.Equal(Screen.FromControl(source).WorkingArea.Location, source.Location);
        Assert.Equal(1, transport.OpenCalls);
    }

    [WinFormsFact]
    public async Task WrongContextMainWindowAndTerminalBodyRejectWithoutPopOut()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var otherContext = Context(new ControlledShellSource()); // same tail/IP, different identity
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        var page = source.TabHost.SelectedTab;
        var original = source.Bounds;
        using var wrong = new ShellWindow(otherContext);
        ShowWindow(wrong);
        var data = Begin(source, 0)!;
        Drop(wrong, data, new Point(60, 12));
        Release(source, wrong.TabStrip.PointToScreen(new Point(60, 12)));
        Assert.Same(page, source.TabHost.SelectedTab);
        Assert.Equal(original, source.Bounds);
        using var main = new Form { Size = new Size(400, 250) };
        ShowWindow(main);
        Begin(source, 0);
        AssertRoot(main, main.PointToScreen(new Point(80, 80)));
        Release(source, main.PointToScreen(new Point(80, 80)));
        Assert.Equal(original, source.Bounds);
        main.Hide();
        source.BringToFront();
        Application.DoEvents();
        Begin(source, 0);
        AssertRoot(source, source.TabHost.PointToScreen(new Point(80, 80)));
        Release(source, source.TabHost.PointToScreen(new Point(80, 80)));
        Assert.Equal(original, source.Bounds);
        Assert.Same(page, source.TabHost.SelectedTab);
        Assert.Equal(1, transport.OpenCalls);
    }

    [WinFormsTheory]
    [InlineData("escape")]
    [InlineData("cancel")]
    [InlineData("closed-tab")]
    [InlineData("closed-source")]
    [InlineData("disconnect")]
    [InlineData("retarget")]
    [InlineData("group-dispose")]
    public async Task CancellationOrSourceInvalidationRejectsSavedDropToken(string reason)
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        using var peer = new ShellWindow(source.Group);
        ShowWindow(peer);
        var page = source.TabHost.SelectedTab!;
        var data = Begin(source, 0)!;
        switch (reason)
        {
            case "escape": Query(source, escape: true); break;
            case "cancel": Invoke(source.TabStrip, "OnQueryContinueDrag", new QueryContinueDragEventArgs(1, false, DragAction.Cancel)); break;
            case "closed-tab": Invoke(source, "CloseTab", 0); break;
            case "closed-source": source.Close(); break;
            case "disconnect":
                context.RequestDisconnect();
                context.ShellSessions.NotifyTransportAvailable(); // reconnect cannot revive this drag
                break;
            case "retarget": context.SelectTail("N200", "192.0.2.2", false); break;
            case "group-dispose": source.Group.Dispose(); break;
        }
        if (!peer.IsDisposed)
        {
            Drop(peer, data, new Point(60, 12));
            Assert.Equal(0, peer.TabHost.TabCount);
        }
        Invoke(Controller(source), "FinishDrag", DragDropEffects.None, new Point(-30000, -30000));
        Assert.Equal(1, transport.OpenCalls);
        if (!page.IsDisposed) Assert.Same(source.TabHost, page.Parent);
    }

    [WinFormsFact]
    public void RendererPendingTabCannotBeginDragOrLoseReservation()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        var page = source.TabHost.SelectedTab;
        Assert.Null(Begin(source, 0));
        Assert.Same(page, source.TabHost.SelectedTab);
        Assert.Equal(0, transport.OpenCalls);
        source.AddSessionTab();
        source.AddSessionTab();
        source.AddSessionTab();
        Assert.Equal(3, source.TabHost.TabCount);
        Assert.False(source.TabStrip.PlusEnabled);
    }

    [WinFormsFact]
    public async Task EndedTabGestureCannotSurviveDisconnectReconnectBetweenCallbacks()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        ShowWindow(source);
        await Open(transport, 1);
        var page = source.TabHost.SelectedTab!;
        var tab = (ShellSessionTab)page.Tag!;
        context.RequestDisconnect();
        await tab.Session!.Completion.WaitAsync(ShellSessionTests.Deadline);
        context.ShellSessions.NotifyTransportAvailable();
        using var peer = new ShellWindow(source.Group);
        ShowWindow(peer);
        var stale = Begin(source, 0)!;
        context.RequestDisconnect();
        context.ShellSessions.NotifyTransportAvailable();
        Drop(peer, stale, new Point(60, 12));
        Assert.Same(source, tab.Host);
        Assert.Same(source.TabHost, page.Parent);
        Assert.Equal(0, peer.TabHost.TabCount);
        Finish(source, default);
        Drop(peer, Begin(source, 0)!, new Point(60, 12));
        Assert.Same(peer, tab.Host);
        Assert.Same(page, peer.TabHost.SelectedTab);
        Assert.True(source.IsDisposed);
        Assert.Equal(1, transport.OpenCalls);
    }

    [WinFormsFact]
    public async Task AttachedOpeningChannelCanMoveButAttachmentInProgressCannot()
    {
        using var gate = new ManualResetEventSlim();
        var transport = new ControlledShellSource { OpenGate = gate };
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        using var peer = new ShellWindow(source.Group);
        try
        {
            ShowWindow(source);
            await transport.OpenEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            ShowWindow(peer);
            var page = source.TabHost.SelectedTab!;
            var tab = (ShellSessionTab)page.Tag!;
            Assert.True(tab.View.IsReady);
            var attachment = typeof(ShellSessionTab).GetProperty("AttachmentCompleted")!;
            attachment.SetValue(tab, false);
            Assert.Null(Begin(source, 0));
            Assert.Same(source.TabHost, page.Parent);
            attachment.SetValue(tab, true);
            Drop(peer, Begin(source, 0)!, new Point(60, 12));
            Assert.Same(page, peer.TabHost.SelectedTab);
            Assert.Same(peer, tab.Host);
            Assert.True(source.IsDisposed);
            Assert.Equal(1, context.ShellSessions.ReservedCount);
            Assert.Equal(1, transport.OpenCalls);
            Assert.Empty(transport.Channels);
        }
        finally { gate.Set(); }
    }

    private static void Query(ShellWindow source, bool escape = false) => Invoke(source.TabStrip, "OnQueryContinueDrag",
        new QueryContinueDragEventArgs(escape ? 1 : 0, escape, DragAction.Continue));
    private static void Release(ShellWindow source, Point screen)
    {
        Query(source);
        Invoke(Controller(source), "FinishDrag", DragDropEffects.None, screen);
    }

    private static object Controller(ShellWindow window) => window.DragController;
    private static IDataObject? Begin(ShellWindow source, int index) => (IDataObject?)Invoke(Controller(source), "BeginDrag", index);
    private static void Finish(ShellWindow source, Point point) => Invoke(Controller(source), "FinishDrag", DragDropEffects.Move, point);
    private void Drop(ShellWindow target, IDataObject data, Point client)
    {
        // These are all test-owned Forms. Being visible/BringToFront alone does not
        // establish the native hit-test precondition when another topmost window exists.
        target.TopMost = true;
        target.BringToFront();
        Application.DoEvents();
        var screen = target.TabStrip.PointToScreen(client);
        AssertRoot(target, screen);
        RouteDrop(target, data, screen);
    }

    private void AssertRoot(Form target, Point screen)
    {
        var root = typeof(ShellTabDragController).GetMethod("RootAt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [screen]);
        var evidence = $"point={screen}; root={root}; target={target.Handle}; bounds={target.Bounds}; dpi={target.DeviceDpi}; screens={string.Join(';', Screen.AllScreens.Select(s => s.Bounds.ToString()))}";
        output.WriteLine(evidence);
        Assert.True(Equals(target.Handle, root), $"Drop fixture root mismatch: {evidence}");
    }

    private static DragDropEffects RouteDrop(ShellWindow target, IDataObject data, Point screen)
    {
        var args = new DragEventArgs(data, 0, screen.X, screen.Y, DragDropEffects.Move, DragDropEffects.None);
        Invoke(target.TabStrip, "OnDragEnter", args);
        Invoke(target.TabStrip, "OnDragDrop", args);
        return args.Effect;
    }

    private static void ShowWindow(Form window)
    {
        // Stable placement independent of the user's cursor/foreground monitor.
        // Every caller owns/disposes the supplied Form, including its topmost state.
        var area = Screen.PrimaryScreen!.WorkingArea;
        window.StartPosition = FormStartPosition.Manual;
        window.Location = new Point(area.X + (area.Width - window.Width) / 2, area.Y + (area.Height - window.Height) / 2);
        window.TopMost = true;
        window.Show();
        window.BringToFront();
        Application.DoEvents();
    }
    private static object? Invoke(object value, string name, params object[] args) => value.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(value, args);
    private static ConnectionContext Context(ControlledShellSource source)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var context = new ConnectionContext(null, new ProcessLauncherModule(messaging, new TestProcessStarter().Start), new PortManager(), shellSource: source);
        context.SelectTail("N100", "192.0.2.1", false);
        context.ShellSessions.NotifyTransportAvailable();
        return context;
    }
    private static Task Open(ControlledShellSource source, int count) => ShellSessionTests.Until(() => source.OpenCalls == count && source.Channels.Count == count);
}
