using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.NativeShell;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection(CredentialStoreTestCollection.Name)]
public sealed class ShellWindowTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    // Renderer-pending pages must reserve capacity before any SSH channel is opened.
    [WinFormsFact]
    public void InlinePlusRespectsThreePendingRenderersBeforeWindowIsShown()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context);
        ClickPlus(window);
        ClickPlus(window);
        ClickPlus(window);
        Assert.Equal(3, Tabs(window).TabCount);
        Assert.False(PlusEnabled(window));
        Assert.Equal(0, source.OpenCalls);
        ClickClose(window, 1);
        Assert.True(PlusEnabled(window));
        ClickPlus(window);
        Assert.Equal(3, Tabs(window).TabCount);
        Assert.Equal(0, source.OpenCalls);
    }

    // A header-hiding host that leaves the native page inset exposes a second, clickable tab row.
    [WinFormsFact]
    public async Task ShellPagesCoverStockHeadersAtNormalAndNarrowSizes()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "UI-TEST", "192.0.2.1");
        using var window = new ShellWindow(context);
        window.Show();
        await UntilOpen(source, 1);
        StopTimer(window);
        View(Tabs(window).TabPages[0]).AppendOutput("Controlled local shell fixture\r\nNo network connection.\r\n$ ");
        await CaptureVisual(window, "shell-window-one.png");
        ClickPlus(window);
        await UntilOpen(source, 2);
        ClickPlus(window);
        await UntilOpen(source, 3);
        foreach (int width in new[] { 900, 480, 720 })
        {
            window.ClientSize = new System.Drawing.Size(width, 400);
            Application.DoEvents();
            var tabs = Tabs(window);
            Assert.Equal(tabs.ClientRectangle, tabs.SelectedTab!.Bounds);
            Assert.Same(tabs.SelectedTab, tabs.GetChildAtPoint(new System.Drawing.Point(10, 5), GetChildAtPointSkip.Invisible));
            Assert.True(View(tabs.SelectedTab).IsReady);
            Assert.Equal(Strip(window).Bottom, tabs.Top);
            await CaptureVisual(window, $"shell-window-three-{width}.png");
        }
        window.ClientSize = new System.Drawing.Size(900, 560);
        ClickClose(window, 2);
        ClickClose(window, 1);
        ClickClose(window, 0);
        Assert.Equal(0, Tabs(window).TabCount);
        await CaptureVisual(window, "shell-window-empty.png");
        window.Close();
    }

    // Status polling must not repaint/rebuild the strip at 33 Hz when no tab state changes.
    [WinFormsFact]
    public async Task UnchangedStatusTickDoesNotInvalidateTabStrip()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context);
        window.Show();
        await UntilOpen(source, 1);
        StopTimer(window);
        Invoke(window, "UpdateStatus");
        int invalidations = 0;
        Strip(window).Invalidated += (_, _) => invalidations++;
        Invoke(window, "UpdateStatus");
        Assert.Equal(0, invalidations);
        window.Close();
    }

    // Accumulated ended tabs must remain reachable without crushing labels/close targets.
    [WinFormsFact]
    public async Task EndedTabsScrollWithSafeCloseTargetsAndPersistentPlus()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context);
        window.Show();
        await UntilOpen(source, 1);
        StopTimer(window);
        for (int i = 0; i < 12; i++)
        {
            var session = Sessions(window)[i];
            source.Channels[i].Finish(false);
            await session.Completion.WaitAsync(ShellSessionTests.Deadline);
            Invoke(window, "UpdateStatus");
            Invoke(window, "AddSessionTab");
            await UntilOpen(source, i + 2);
        }
        var strip = Strip(window);
        strip.Width = 480;
        Application.DoEvents();
        // Wheel forward to the latest page; right-edge + must still be usable.
        Wheel(strip, -120 * 20);
        Click(strip, strip.Width - Scale(strip, 14));
        Assert.Equal(14, Tabs(window).TabCount);
        await UntilOpen(source, 14);
        var selected = Tabs(window).SelectedTab;
        var oldest = View(Tabs(window).TabPages[0]);
        Wheel(strip, 120 * 20);
        Click(strip, Scale(strip, 24 + 110));
        Assert.True(oldest.IsDisposed);
        Assert.Equal(13, Tabs(window).TabCount);
        Assert.Same(selected, Tabs(window).SelectedTab);
        Assert.Same(selected, Tabs(window).GetChildAtPoint(new System.Drawing.Point(Tabs(window).Width - 5, 5), GetChildAtPointSkip.Invisible));
        Assert.False(IsWindowVisible(FindWindowEx(Tabs(window).Handle, IntPtr.Zero, "msctls_updown32", null)));
        await CaptureVisual(window, "shell-window-overflow.png");
        window.Close();
    }

    // A close action that uses SelectedTab instead of the clicked index kills the wrong channel.
    [WinFormsFact]
    public async Task InlineCloseTargetsBackgroundTabWithoutChangingSelectedSession()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context);
        window.Show();
        await UntilOpen(source, 1);
        ClickPlus(window);
        await UntilOpen(source, 2);
        ClickPlus(window);
        await UntilOpen(source, 3);
        var sessions = Sessions(window);
        var selected = Tabs(window).SelectedTab;
        var selectedView = View(selected!);
        int selections = 0;
        Tabs(window).SelectedIndexChanged += (_, _) => selections++;

        ClickClose(window, 0);
        await sessions[0].Completion.WaitAsync(ShellSessionTests.Deadline);

        Assert.Same(selected, Tabs(window).SelectedTab);
        Assert.Equal(0, selections);
        Assert.Equal(0, source.Channels[1].DisposeCount);
        Assert.Equal(0, source.Channels[2].DisposeCount);
        selectedView.AppendOutput("AB\x1b[6n");
        await ShellSessionTests.Until(() => source.Channels[2].WrittenText == "\x1b[1;3R");
        Assert.Empty(source.Channels[1].WrittenText);
        window.Close();
    }

    // Suppressing the final X (the main-app default) prevents closing/reopening an empty shell window.
    [WinFormsFact]
    public async Task LastInlineCloseLeavesEmptyWindowWithWorkingInlinePlus()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context);
        window.Show();
        await UntilOpen(source, 1);
        Assert.Empty(window.Controls.OfType<ToolStrip>().Where(s => s is not StatusStrip));
        var oldView = View(Tabs(window).TabPages[0]);
        ClickClose(window, 0);
        await ShellSessionTests.Until(() => context.ShellSessions.ReservedCount == 0);
        Assert.False(window.IsDisposed);
        Assert.True(oldView.IsDisposed);
        Assert.Equal(0, Tabs(window).TabCount);
        Invoke(window, "UpdateStatus");
        ClickPlus(window);
        await UntilOpen(source, 2);
        Assert.Equal(1, Tabs(window).TabCount);
        Assert.NotSame(oldView, View(Tabs(window).TabPages[0]));
        window.Close();
    }

    // Releasing capacity before channel close completes, or ignoring disconnect, opens forbidden sessions.
    [WinFormsFact]
    public async Task InlinePlusHonorsRunningClosingAndDisconnectedCapacity()
    {
        using var gate = new System.Threading.ManualResetEventSlim();
        var source = new ControlledShellSource { CloseGate = gate };
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context);
        try
        {
            window.Show();
            await UntilOpen(source, 1);
            ClickPlus(window);
            await UntilOpen(source, 2);
            ClickPlus(window);
            await UntilOpen(source, 3);
            ClickPlus(window);
            Assert.Equal(3, Tabs(window).TabCount);
            ClickClose(window, 1);
            await source.Channels[1].CloseEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            ClickPlus(window);
            Assert.Equal(2, Tabs(window).TabCount);
            Assert.Equal(3, source.OpenCalls);
            context.RequestDisconnect();
            gate.Set();
            await ShellSessionTests.Until(() => context.ShellSessions.ReservedCount == 0);
            Invoke(window, "UpdateStatus");
            ClickPlus(window);
            Assert.Equal(2, Tabs(window).TabCount);
            Assert.Equal(3, source.OpenCalls);
            context.ShellSessions.NotifyTransportAvailable();
            Invoke(window, "UpdateStatus");
            ClickPlus(window);
            await UntilOpen(source, 4);
            Assert.Equal(3, Tabs(window).TabCount);
        }
        finally { gate.Set(); window.Close(); }
    }

    // A global/active-tab shell registry would reuse the wrong owner or close its peer.
    [WinFormsFact]
    public async Task WindowsReuseOnlyTheirContextAndCloseOnlyTheirOwnChannels()
    {
        var firstSource = new ControlledShellSource();
        var secondSource = new ControlledShellSource();
        using var first = CreateContext(firstSource, "N100", "192.0.2.1");
        using var second = CreateContext(secondSource, "N200", "192.0.2.2");
        using var firstGroup = new ShellWindowGroup(first);
        using var secondGroup = new ShellWindowGroup(second);
        var firstWindow = Open(firstGroup);
        await UntilOpen(firstSource, 1);
        Assert.Same(firstWindow, Open(firstGroup));
        var secondWindow = Open(secondGroup);
        await UntilOpen(secondSource, 1);
        Assert.NotSame(firstWindow, secondWindow);
        Assert.Contains("N100", firstWindow.Text);
        Assert.Contains("192.0.2.2", secondWindow.Text);
        firstWindow.Close();
        await ShellSessionTests.Until(() => first.ShellSessions.ReservedCount == 0);
        Assert.Equal(0, secondSource.Channels[0].DisposeCount);
        Assert.False(secondWindow.IsDisposed);
        secondWindow.Close();
    }

    // Retarget must discard old presentation; reconnect must never silently open a channel.
    [WinFormsFact]
    public async Task ReconnectRetainsEndedTabsButRetargetClosesOldWindow()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var group = new ShellWindowGroup(context);
        var window = Open(group);
        await UntilOpen(source, 1);
        context.RequestDisconnect();
        await ShellSessionTests.Until(() => context.ShellSessions.ReservedCount == 0);
        context.ShellSessions.NotifyTransportAvailable();
        Assert.Same(window, Open(group));
        await ShellSessionTests.Until(() => PlusEnabled(window));
        Assert.Equal(1, source.OpenCalls);
        Assert.Single(Tabs(window).TabPages.Cast<TabPage>());
        context.SelectTail("N100", "192.0.2.1", false);
        Assert.False(window.IsDisposed);
        context.ShellSessions.NotifyTransportAvailable();
        Invoke(window, "UpdateStatus");
        ClickPlus(window);
        await UntilOpen(source, 2);
        Assert.Equal(2, Tabs(window).TabCount);
        context.SelectTail("N200", "192.0.2.2", false);
        Assert.True(window.IsDisposed);
        context.ShellSessions.NotifyTransportAvailable();
        using var replacementGroup = new ShellWindowGroup(context);
        var replacement = Open(replacementGroup);
        await UntilOpen(source, 3);
        Assert.NotSame(window, replacement);
        Assert.Single(Tabs(replacement).TabPages.Cast<TabPage>());
        replacement.Close();
    }

    // Opening hidden controls early loses startup output; per-tab drains can triple UI work.
    [WinFormsFact]
    public async Task ThreeTabsShareBoundedDrainAndHiddenTabsStayAttached()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var group = new ShellWindowGroup(context);
        var window = Open(group);
        await UntilOpen(source, 1);
        ClickPlus(window);
        await UntilOpen(source, 2);
        ClickPlus(window);
        await UntilOpen(source, 3);
        Assert.False(PlusEnabled(window));
        StopTimer(window);
        var sessions = Sessions(window);
        foreach (var channel in source.Channels) channel.Feed(Encoding.UTF8.GetBytes(new string('x', 40000)));
        await ShellSessionTests.Until(() => sessions.All(s => s.PendingOutputCharacters == 40000));
        Invoke(((ShellWindow)window).Group, "DrainOutput");
        Assert.Equal(32768, 120000 - sessions.Sum(s => s.PendingOutputCharacters));
        Assert.All(sessions, s => Assert.True(s.PendingOutputCharacters < 40000));
        var original = View(Tabs(window).TabPages[0]);
        Click(Strip(window), Scale(Strip(window), 60));
        Application.DoEvents();
        Assert.Equal(0, Tabs(window).SelectedIndex);
        Assert.Same(original, View(Tabs(window).TabPages[0]));
        Assert.True(original.IsReady);
        ClickClose(window, 0);
        await sessions[0].Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.True(original.IsDisposed);
        Assert.Equal(2, context.ShellSessions.ReservedCount);
        window.Close();
    }

    // Completed EOF/error output must survive owner cleanup, but only in its original view.
    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedFinalOutputDrainsOnlyIntoOriginalEndedView(bool error)
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var group = new ShellWindowGroup(context);
        var window = Open(group);
        await UntilOpen(source, 1);
        StopTimer(window);
        var old = Assert.Single(Sessions(window));
        source.Channels[0].Feed(Encoding.UTF8.GetBytes("final"));
        source.Channels[0].Finish(error);
        await old.Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(0, context.ShellSessions.ReservedCount);
        context.RequestDisconnect();
        context.ShellSessions.NotifyTransportAvailable();
        Invoke(window, "UpdateStatus");
        ClickPlus(window);
        await UntilOpen(source, 2);
        Invoke(((ShellWindow)window).Group, "DrainOutput");
        Assert.Equal(0, old.PendingOutputCharacters);
        Assert.False(old.TryQueueInput("stale"));
        var replies = new List<string>();
        var oldView = View(Tabs(window).TabPages[0]);
        oldView.InputReceived += replies.Add;
        oldView.AppendOutput("\x1b[6n");
        Application.DoEvents();
        Assert.Contains("\x1b[1;6R", replies);
        Assert.Empty(source.Channels[1].WrittenText);
        context.SelectTail("N200", "192.0.2.2", false);
        Assert.True(oldView.IsDisposed);
        Assert.True(window.IsDisposed);
    }

    // A renderer-ready race must not create a channel before its HWND exists.
    [WinFormsFact]
    public async Task WindowWaitsForNativeReadyAndDisposalNeverWaitsForOwnedChannelClose()
    {
        using var gate = new System.Threading.ManualResetEventSlim();
        var source = new ControlledShellSource { CloseGate = gate };
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var window = new ShellWindow(context) { Left = -20000, Top = -20000, StartPosition = FormStartPosition.Manual };
        Assert.Equal(0, source.OpenCalls);
        Assert.False(View(Tabs(window).TabPages[0]).IsReady);
        window.Show();
        await UntilOpen(source, 1);
        var session = Assert.Single(Sessions(window));
        Assert.True(await session.Ready.WaitAsync(ShellSessionTests.Deadline));
        try
        {
            window.Close();
            await source.Channels[0].CloseEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            Assert.True(window.IsDisposed);
            Assert.False(session.Completion.IsCompleted);
            Assert.Equal(1, context.ShellSessions.ReservedCount);
        }
        finally { gate.Set(); }
        await session.Completion.WaitAsync(ShellSessionTests.Deadline);
    }

    [WinFormsFact]
    public async Task LegacyGroupFocusesMostRecentPeerAndReplacementGroupOpensFreshChannel()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var group = new ShellWindowGroup(context);
        var first = (ShellWindow)Open(group);
        await UntilOpen(source, 1);
        ClickPlus(first);
        await UntilOpen(source, 2);
        var second = first.Group.PopOut(first, 0, new System.Drawing.Point(-20000, -20000))!;
        Assert.Same(second, Open(group));
        first.Present();
        Assert.Same(first, Open(group));
        first.Close();
        Assert.Same(second, Open(group));
        Assert.Equal(2, source.OpenCalls);
        second.Close();
        await ShellSessionTests.Until(() => context.ShellSessions.ReservedCount == 0);
        using var replacementGroup = new ShellWindowGroup(context);
        var replacement = Open(replacementGroup);
        await UntilOpen(source, 3);
        Assert.NotSame(second, replacement);
        replacement.Close();
    }

    [WinFormsFact]
    public async Task ExplicitLegacyGroupDisposalClosesEveryOwnedPeer()
    {
        var source = new ControlledShellSource();
        using var context = CreateContext(source, "N100", "192.0.2.1");
        using var group = new ShellWindowGroup(context);
        var first = (ShellWindow)Open(group);
        await UntilOpen(source, 1);
        ClickPlus(first);
        await UntilOpen(source, 2);
        var second = first.Group.PopOut(first, 0, new System.Drawing.Point(-20000, -20000))!;
        group.Dispose();
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
        await ShellSessionTests.Until(() => context.ShellSessions.ReservedCount == 0);
        Assert.All(source.Channels, channel => Assert.Equal(1, channel.DisposeCount));
    }

    private static ConnectionContext CreateContext(ControlledShellSource source, string tail, string ip)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var context = new ConnectionContext(null, new ProcessLauncherModule(messaging, new TestProcessStarter().Start), new PortManager(), shellSource: source);
        context.SelectTail(tail, ip, false);
        context.ShellSessions.NotifyTransportAvailable();
        return context;
    }
    // Source-only legacy group coverage until Task8. No main-app routing registry.
    private static Form Open(ShellWindowGroup group)
    {
        var window = group.Present();
        window.Location = new System.Drawing.Point(-20000, -20000);
        Application.DoEvents();
        return window;
    }
    private static async Task UntilOpen(ControlledShellSource source, int count) => await ShellSessionTests.Until(() => source.OpenCalls == count && source.Channels.Count == count);
    private static TabControl Tabs(Form window) => window.Controls.OfType<TabControl>().Single();
    private static NativeTerminalView View(TabPage page) => page.Controls.OfType<NativeTerminalView>().Single();
    private static TabStripControl Strip(Form window) => Assert.Single(window.Controls.OfType<TabStripControl>());
    private static bool PlusEnabled(Form window) => Strip(window).PlusEnabled;
    private static void ClickPlus(Form window)
    {
        var strip = Strip(window);
        int tabWidth = (int)Math.Ceiling(120 * strip.DeviceDpi / 96f);
        Click(strip, Tabs(window).TabCount * tabWidth + (int)Math.Ceiling(14 * strip.DeviceDpi / 96f));
    }
    private static void ClickClose(Form window, int index)
    {
        var strip = Strip(window);
        Click(strip, (int)Math.Ceiling(((index + 1) * 120 - 10) * strip.DeviceDpi / 96f));
    }
    private static void Click(Control control, int x) => typeof(Control).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [new MouseEventArgs(MouseButtons.Left, 1, x, control.Height / 2, 0)]);
    private static void Wheel(Control control, int delta) => typeof(Control).GetMethod("OnMouseWheel", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [new MouseEventArgs(MouseButtons.None, 0, 0, 0, delta)]);
    private static int Scale(Control control, int logical) => (int)Math.Ceiling(logical * control.DeviceDpi / 96f);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    private static async Task CaptureVisual(Form window, string name)
    {
        var directory = Environment.GetEnvironmentVariable("CONNECTOR_SHELL_VISUAL_OUTPUT");
        var script = Environment.GetEnvironmentVariable("CONNECTOR_SCREENSHOT_SCRIPT");
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(script)) return;
        // The optional QA path captures only this owned, controlled-channel window.
        window.Activate();
        window.Refresh();
        await Task.Delay(150);
        using (var bitmap = new System.Drawing.Bitmap(window.Width, window.Height))
        {
            window.DrawToBitmap(bitmap, new System.Drawing.Rectangle(System.Drawing.Point.Empty, window.Size));
            Integration.TabStripControlTests.SaveVisual(bitmap, name);
        }
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Path", System.IO.Path.Combine(directory, name.Replace(".png", ".screen.png", StringComparison.Ordinal)), "-WindowHandle", window.Handle.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
    private static ShellSession[] Sessions(Form window) => Tabs(window).TabPages.Cast<TabPage>().Select(p => (ShellSession)Field(p.Tag!, "Session")).ToArray();
    private static void StopTimer(Form window) => ((Timer)Field(((ShellWindow)window).Group, "_timer")).Stop();
    private static object Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(target)!;
    private static void Invoke(object target, string name, params object[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
}
