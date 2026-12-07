using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TheConnectorApp.NativeShell;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection(CredentialStoreTestCollection.Name)]
public class ShellWindowGroupTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    // Reindexing must preserve the native HWND, native terminal and saved buffer.
    [WinFormsFact]
    public async Task NativeInsertionAndSameHostReorderPreserveIdentityAndHistory()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var source = new ShellWindow(context);
        source.Show();
        await Open(transport, 1);
        var page = Tabs(source).SelectedTab!;
        var view = View(page);
        var element = view.Controls.OfType<System.Windows.Forms.Integration.ElementHost>().Single();
        var terminal = (Microsoft.Terminal.Wpf.TerminalControl)element.Child;
        var find = typeof(NativeTerminalTransferTests).GetMethod("FindVisual", BindingFlags.Static | BindingFlags.NonPublic)!;
        var container = (Microsoft.Terminal.Wpf.TerminalContainer)find.MakeGenericMethod(typeof(Microsoft.Terminal.Wpf.TerminalContainer)).Invoke(null, [terminal])!;
        var scroll = (System.Windows.Controls.Primitives.ScrollBar)find.MakeGenericMethod(typeof(System.Windows.Controls.Primitives.ScrollBar)).Invoke(null, [terminal])!;
        var pointer = Field(container, "terminal");
        var identity = (page.Handle, view.Handle, element.Handle, container.Handle, pointer);
        int destroyed = 0;
        view.HandleDestroyed += (_, _) => destroyed++;
        view.Ready += (_, _) => destroyed++;
        view.AppendOutput("HISTORY\r\n" + string.Concat(Enumerable.Repeat("middle\r\n", 98)) + "TAIL\r\n\x1b[2J\x1b[HAB");
        Application.DoEvents();
        using var destination = new Form { ClientSize = source.ClientSize, ShowInTaskbar = false };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        destination.Controls.Add(tabs);
        tabs.TabPages.Add(new TabPage("peer"));
        destination.Show();
        tabs.TabPages.Add(page);
        tabs.TabPages.Remove(page);
        tabs.TabPages.Insert(0, page);
        tabs.SelectedTab = page;
        Application.DoEvents();
        Check();
        tabs.TabPages.Remove(page);
        tabs.TabPages.Insert(1, page);
        tabs.SelectedTab = page;
        Application.DoEvents();
        Check();
        source.Close();
        Check();
        // This characterization used raw Forms, so explicitly end the real session.
        Session(page).Close();

        void Check()
        {
            Assert.Equal(identity, (page.Handle, view.Handle, element.Handle, container.Handle, Field(container, "terminal")));
            Assert.Equal(0, destroyed);
            Assert.Equal(0, transport.Channels[0].DisposeCount);
            Assert.Equal(1, transport.OpenCalls);
            Assert.True(scroll.Maximum > 0);
            var helper = typeof(NativeTerminalTransferTests);
            helper.GetMethod("TerminalUserScroll", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [pointer, 0]);
            Assert.Equal("HISTORY", helper.GetMethod("SelectFirstLine", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [terminal, container]));
            helper.GetMethod("TerminalUserScroll", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [pointer, (int)scroll.Maximum]);
            Assert.Equal("AB", helper.GetMethod("SelectFirstLine", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [terminal, container]));
        }
    }
    // A move that closes/reopens the tab loses both the native view and the channel.
    [WinFormsTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task MoveKeepsSelectedOrBackgroundTabAliveAfterOriginalWindowCloses(int index)
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var source = Present(group);
        await Open(transport, 1);
        Invoke(source, "AddSessionTab");
        await Open(transport, 2);
        var page = Tabs(source).TabPages[index];
        var view = View(page);
        var session = Session(page);
        view.AppendOutput("AB");
        using var destination = Empty(group);
        destination.Show();

        Assert.True(Move(group, source, index, destination, 0));
        source.Close();
        Assert.False(view.IsDisposed);
        Assert.Same(page, Tabs(destination).SelectedTab);
        Assert.Same(session, Session(page));
        Assert.Equal(2, transport.OpenCalls);
        Assert.Equal(0, transport.Channels[index].DisposeCount);
        Assert.True(session.TryQueueInput("same session"));
        view.AppendOutput("\x1b[6n");
        await ShellSessionTests.Until(() => transport.Channels[index].WrittenText == "same session\x1b[1;3R");
    }

    // Ignoring renderer-pending peers allows more than three explicit opens.
    [WinFormsFact]
    public void PendingTabsShareCapacityAndCannotMoveUntilAttachmentCompletes()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        using var first = Empty(group);
        using var second = Empty(group);
        Invoke(first, "AddSessionTab");
        Invoke(second, "AddSessionTab");
        Invoke(first, "AddSessionTab");
        Invoke(second, "AddSessionTab");
        Assert.Equal(2, Tabs(first).TabCount);
        Assert.Equal(1, Tabs(second).TabCount);
        Assert.False(Strip(first).PlusEnabled);
        Assert.False(Strip(second).PlusEnabled);
        Assert.False(Move(group, first, 0, second, 0));
        Assert.Equal(0, transport.OpenCalls);
        Invoke(first, "CloseTab", 0);
        Assert.True(Strip(second).PlusEnabled);
    }

    // Native IsReady becomes true before the posted Ready handler finishes attachment.
    [WinFormsFact]
    public async Task NativeReadyWithoutCompletedAttachmentCannotTransferOrLosePendingSlot()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        using var source = Empty(group);
        using var destination = Empty(group);
        Invoke(source, "AddSessionTab");
        var page = Tabs(source).TabPages[0];
        var view = View(page);
        var element = view.Controls.OfType<System.Windows.Forms.Integration.ElementHost>().Single();
        var terminal = (Microsoft.Terminal.Wpf.TerminalControl)element.Child;
        bool attempted = false;
        terminal.Loaded += (_, _) =>
        {
            Assert.True(view.IsReady);
            Assert.Equal(0, transport.OpenCalls);
            attempted = true;
            Assert.False(Move(group, source, 0, destination, 0));
            Assert.Same(page, Tabs(source).TabPages[0]);
        };
        source.Show();
        await Open(transport, 1);
        Assert.True(attempted);
        Assert.Equal(1, context.ShellSessions.ReservedCount);
    }

    // Releasing a closing slot on window disposal permits forbidden new channels.
    [WinFormsFact]
    public async Task OpenAndClosingSlotsRemainSharedAcrossPeerWindowsAndReplacementGroups()
    {
        using var closeGate = new ManualResetEventSlim();
        var transport = new ControlledShellSource { CloseGate = closeGate };
        using var context = Context(transport);
        using var group = Group(context);
        var first = Present(group);
        try
        {
            await Open(transport, 1);
            Invoke(first, "AddSessionTab");
            await Open(transport, 2);
            var second = PopOut(group, first, 0)!;
            Invoke(second, "AddSessionTab");
            await Open(transport, 3);
            Assert.False(Strip(first).PlusEnabled);
            Assert.False(Strip(second).PlusEnabled);
            second.Close();
            await transport.Channels[0].CloseEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            Invoke(first, "AddSessionTab");
            Assert.Equal(1, Tabs(first).TabCount);
            group.Dispose();
            using var replacement = Group(context);
            var empty = Present(replacement);
            Assert.Equal(0, Tabs(empty).TabCount);
            Assert.Equal(3, context.ShellSessions.ReservedCount);
        }
        finally { closeGate.Set(); }
    }

    // Opening is a transport state, not a reason to reconstruct an attached view.
    [WinFormsFact]
    public async Task AttachedOpeningTabCanMoveWithoutAnotherOpen()
    {
        using var openGate = new ManualResetEventSlim();
        var transport = new ControlledShellSource { OpenGate = openGate };
        using var context = Context(transport);
        using var group = Group(context);
        var source = Present(group);
        await transport.OpenEntered.Task.WaitAsync(ShellSessionTests.Deadline);
        var page = Tabs(source).TabPages[0];
        using var destination = Empty(group);
        destination.Show();
        try
        {
            Assert.True(Move(group, source, 0, destination, 0));
            Assert.True(source.IsDisposed);
            Assert.Same(page, Tabs(destination).SelectedTab);
            Assert.Equal(1, transport.OpenCalls);
        }
        finally { openGate.Set(); }
        Assert.True(await Session(page).Ready.WaitAsync(ShellSessionTests.Deadline));
    }

    // A matching tail/IP must not permit transfers between different contexts.
    [WinFormsFact]
    public async Task CrossContextAndStaleWindowMovesAreRejectedWithoutChangingSelection()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var otherContext = Context(new ControlledShellSource());
        using var group = Group(context);
        using var other = Group(otherContext);
        var source = Present(group);
        await Open(transport, 1);
        using var foreign = Empty(other);
        var page = Tabs(source).SelectedTab;
        Assert.False(Move(group, source, 0, foreign, 0));
        Assert.Same(page, Tabs(source).SelectedTab);
        using var closed = Empty(group);
        closed.Dispose();
        Assert.False(Move(group, source, 0, closed, 0));
        context.SelectTail("N200", "192.0.2.2", false);
        Assert.True(source.IsDisposed);
        Assert.False(Move(group, source, 0, closed, 0));
    }

    // Moving ended output must not acquire a fresh transport or replay input.
    [WinFormsFact]
    public async Task DisconnectedEndedOutputMovesIntactAndReconnectRequiresExplicitPlus()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var source = Present(group);
        await Open(transport, 1);
        var page = Tabs(source).SelectedTab!;
        var view = View(page);
        view.AppendOutput("retained");
        context.RequestDisconnect();
        await Session(page).Completion.WaitAsync(ShellSessionTests.Deadline);
        using var destination = Empty(group);
        destination.Show();
        Assert.True(Move(group, source, 0, destination, 0));
        Assert.False(Session(page).TryQueueInput("stale"));
        Assert.False(Strip(destination).PlusEnabled);
        var replies = new System.Collections.Generic.List<string>();
        view.InputReceived += replies.Add;
        view.AppendOutput("\x1b[6n");
        await ShellSessionTests.Until(() => replies.Contains("\x1b[1;9R"));
        context.ShellSessions.NotifyTransportAvailable();
        Assert.Same(destination, Present(group));
        Assert.Equal(1, transport.OpenCalls);
        Invoke(destination, "AddSessionTab");
        await Open(transport, 2);
        Assert.Same(page, Tabs(destination).TabPages[0]);
    }

    // Per-window timers multiply the 32 Ki-character budget and starve hidden views.
    [WinFormsFact]
    public async Task AllWindowsUseOneRotatingBoundedOutputDrain()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var first = Present(group);
        await Open(transport, 1);
        Invoke(first, "AddSessionTab");
        await Open(transport, 2);
        Invoke(first, "AddSessionTab");
        await Open(transport, 3);
        var sessions = Tabs(first).TabPages.Cast<TabPage>().Select(Session).ToArray();
        var second = PopOut(group, first, 0)!;
        StopTimer(group);
        second.Hide();
        foreach (var channel in transport.Channels) channel.Feed(Encoding.UTF8.GetBytes(new string('x', 40000)));
        await ShellSessionTests.Until(() => sessions.All(session => session.PendingOutputCharacters == 40000));
        Invoke(group, "DrainOutput");
        Assert.Equal(32768, 120000 - sessions.Sum(session => session.PendingOutputCharacters));
        Assert.All(sessions, session => Assert.True(session.PendingOutputCharacters < 40000));
    }

    // Preparing an empty destination must not steal MRU or create a shell.
    [WinFormsFact]
    public async Task PopOutUsesLastActiveWindowAndLoneTabRepositionsWithoutReplacement()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var first = Present(group);
        await Open(transport, 1);
        using (var prepared = Empty(group)) Assert.Same(first, Present(group));
        var page = Tabs(first).SelectedTab;
        Assert.Same(first, PopOut(group, first, 0));
        Assert.Same(page, Tabs(first).SelectedTab);
        Invoke(first, "AddSessionTab");
        await Open(transport, 2);
        var second = PopOut(group, first, 0)!;
        Assert.Same(second, Present(group));
        first.Present();
        Assert.Same(first, Present(group));
        first.Close();
        Assert.Same(second, Present(group));
        Assert.Equal(2, transport.OpenCalls);
    }

    // Disposal must stop scheduling and release context callbacks, without channel cleanup waits.
    [WinFormsFact]
    public async Task LastWindowClosesGroupOnceAndRetargetClosesEveryPeer()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        int closed = 0;
        group.GetType().GetEvent("Closed")!.AddEventHandler(group, (Action)(() => closed++));
        var first = Present(group);
        await Open(transport, 1);
        Invoke(first, "AddSessionTab");
        await Open(transport, 2);
        var second = PopOut(group, first, 0)!;
        context.SelectTail("N200", "192.0.2.2", false);
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
        Assert.Equal(1, closed);
        var timer = (System.Windows.Forms.Timer)Field(group, "_timer");
        Assert.False(timer.Enabled);
        group.Dispose();
        context.SelectTail("N300", "192.0.2.3", false);
        Assert.Equal(1, closed);
    }

    // Rollback must restore the original index/selection, never close or reopen.
    [WinFormsFact]
    public async Task RecoverableCollectionFailureRestoresOriginalPageAndBothSelections()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var source = Present(group);
        await Open(transport, 1);
        Invoke(source, "AddSessionTab");
        await Open(transport, 2);
        using var destination = Empty(group);
        destination.Show();
        Invoke(destination, "AddSessionTab");
        await Open(transport, 3);
        var moved = Tabs(source).TabPages[0];
        var selected = Tabs(source).SelectedTab;
        var otherSelected = Tabs(destination).SelectedTab;
        source.Present();
        bool fail = true;
        Tabs(destination).ControlAdded += (_, _) =>
        {
            if (!fail) return;
            fail = false;
            throw new InvalidOperationException("Controlled transfer failure");
        };
        Assert.False(Move(group, source, 0, destination, 0));
        Assert.Same(moved, Tabs(source).TabPages[0]);
        Assert.Same(selected, Tabs(source).SelectedTab);
        Assert.Same(otherSelected, Tabs(destination).SelectedTab);
        Assert.Same(source, Present(group));
        Assert.False(View(moved).IsDisposed);
        Assert.Equal(0, transport.Channels[0].DisposeCount);
        Assert.Equal(3, transport.OpenCalls);
    }

    // Reentrant context/window closure must cancel safely, without resurrecting a host.
    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosureDuringCollectionTransferCancelsWithoutResurrection(bool invalidate)
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var source = Present(group);
        await Open(transport, 1);
        using var destination = Empty(group);
        destination.Show();
        var page = Tabs(source).TabPages[0];
        bool first = true;
        Tabs(destination).ControlAdded += (_, _) =>
        {
            if (!first) return;
            first = false;
            if (invalidate) context.SelectTail("N200", "192.0.2.2", false);
            else destination.Close();
        };
        Assert.False(Move(group, source, 0, destination, 0));
        Assert.True(destination.IsDisposed);
        Assert.Equal(invalidate, source.IsDisposed);
        if (!invalidate)
        {
            Assert.Same(page, Tabs(source).SelectedTab);
            Assert.False(View(page).IsDisposed);
            Assert.True(Session(page).TryQueueInput("survived cancellation"));
        }
        Assert.Equal(1, transport.OpenCalls);
    }

    // Same-window insertion positions must work in both directions without changing labels.
    [WinFormsFact]
    public async Task ReorderAndInsertionKeepPageIdentityAndUniqueGroupLabels()
    {
        var transport = new ControlledShellSource();
        using var context = Context(transport);
        using var group = Group(context);
        var source = Present(group);
        await Open(transport, 1);
        Invoke(source, "AddSessionTab");
        await Open(transport, 2);
        Invoke(source, "AddSessionTab");
        await Open(transport, 3);
        var pages = Tabs(source).TabPages.Cast<TabPage>().ToArray();
        Assert.True(Move(group, source, 0, source, 3));
        Assert.Equal(new[] { pages[1], pages[2], pages[0] }, Tabs(source).TabPages.Cast<TabPage>());
        Assert.True(Move(group, source, 2, source, 0));
        Assert.Equal(pages, Tabs(source).TabPages.Cast<TabPage>());
        var second = PopOut(group, source, 1)!;
        Assert.True(Move(group, source, 1, second, 0));
        Assert.Equal(new[] { pages[2], pages[1] }, Tabs(second).TabPages.Cast<TabPage>());
        Assert.Equal(new[] { "Shell 1", "Shell 2", "Shell 3" }, pages.Select(page => page.Text));
        Assert.Equal(3, transport.OpenCalls);
        Assert.All(transport.Channels, channel => Assert.Equal(0, channel.DisposeCount));
    }

    [WinFormsFact]
    public void ClosedGroupCanBeCollectedWhileItsContextRemainsAlive()
    {
        using var context = Context(new ControlledShellSource());
        var reference = CreateClosedGroup(context);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(reference.IsAlive);
        GC.KeepAlive(context);
    }

    [WinFormsFact]
    public async Task BackgroundInvalidationClosesRendererPendingWindowWithoutAWindowHandle()
    {
        using var context = Context(new ControlledShellSource());
        using var group = Group(context);
        using var window = Empty(group);
        Invoke(window, "AddSessionTab");
        Assert.False(window.IsHandleCreated);
        await Task.Run(() => context.SelectTail("N200", "192.0.2.2", false));
        await ShellSessionTests.Until(() => window.IsDisposed);
        Assert.True(window.IsDisposed);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference CreateClosedGroup(ConnectionContext context)
    {
        var group = new ShellWindowGroup(context);
        using (var window = new ShellWindow(group)) window.Close();
        return new WeakReference(group);
    }

    private static ShellWindowGroup Group(ConnectionContext context) => new(context);
    private static ShellWindow Empty(ShellWindowGroup group) => new(group);
    private static ShellWindow Present(ShellWindowGroup group)
    {
        var window = group.Present();
        window.Location = new Point(-20000, -20000);
        return window;
    }
    private static bool Move(ShellWindowGroup group, ShellWindow source, int index, ShellWindow destination, int insertion) => group.TryMoveTab(source, index, destination, insertion);
    private static ShellWindow? PopOut(ShellWindowGroup group, ShellWindow source, int index) => group.PopOut(source, index, new Point(-20000, -20000));
    private static ConnectionContext Context(ControlledShellSource source)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var context = new ConnectionContext(null, new ProcessLauncherModule(messaging, new TestProcessStarter().Start), new PortManager(), shellSource: source);
        context.SelectTail("N100", "192.0.2.1", false);
        context.ShellSessions.NotifyTransportAvailable();
        return context;
    }
    private static async Task Open(ControlledShellSource source, int count) => await ShellSessionTests.Until(() => source.OpenCalls == count && source.Channels.Count == count);
    private static TabControl Tabs(ShellWindow window) => window.Controls.OfType<TabControl>().Single();
    private static TabStripControl Strip(ShellWindow window) => window.Controls.OfType<TabStripControl>().Single();
    private static NativeTerminalView View(TabPage page) => page.Controls.OfType<NativeTerminalView>().Single();
    private static ShellSession Session(TabPage page) => (ShellSession)Field(page.Tag!, "Session");
    private static void StopTimer(IDisposable group) => ((System.Windows.Forms.Timer)Field(group, "_timer")).Stop();
    private static object Field(object value, string name) => value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(value)!;
    private static object? Invoke(object value, string name, params object[] args) => value.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(value, args);
}
