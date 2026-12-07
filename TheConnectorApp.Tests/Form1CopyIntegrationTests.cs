using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TheConnectorApp;
using TheConnectorApp.CopyStations;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

[Collection(CredentialStoreTestCollection.Name)]
public sealed class Form1CopyIntegrationTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    private static CopyStationEntry Station(string name, string ip) =>
        new("SGU", "St. George, UT", "Copy station", name, ip, "VNC");

    [StaFact(Timeout = 30_000)]
    public void DoubleClickHandoff_CommitsStandardTailInputSeededWindowsAndHidesQuickLinks()
    {
        using var form = CreateOffscreenForm();
        var entry = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, entry);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(entry));

            var context = Contexts(form)[0];
            Assert.Equal("St. George, UT-Copy station", context.Tail);
            Assert.Equal("192.0.2.61", context.TargetIp);
            Assert.True(context.IsWindowsTail);
            Assert.Equal(ConnectionPhase.Idle, context.Phase);
            Assert.False(context.IsPinging);
            var synth = Field<List<TailEntry?>>(form, "_tabSelectedCsvEntries")[0]!;
            Assert.Equal(string.Empty, synth.Serial);
            Assert.Equal("Copy station", synth.Category);
            Assert.Null(Field<List<TailEntry?>>(form, "_tabOverrideEntries")[0]); // standard path, not the override editor
            Assert.Equal(TabSelectionKind.Copy, Field<List<TabSelectionKind>>(form, "_tabSelectionKinds")[0]);
            Assert.False(Control<Button>(form, "dplButton").Visible);
            Assert.False(Control<Button>(form, "logsButton").Visible);
            Assert.Equal("St. George, UT-Copy station", (Control<ComboBox>(form, "tailDropdown").SelectedItem as TailEntry)?.Tail);
            Assert.False(Control<TextBox>(form, "tailEditBox").Visible);
            Assert.DoesNotContain(Field<List<TailEntry>>(form, "_allEntries"), e => e.Tail == "St. George, UT-Copy station");
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void StaleEntry_IsRejectedWithoutTouchingTheTab()
    {
        using var form = CreateOffscreenForm();
        var controller = OpenCopyWith(form, Station("hw-copy-station-03", "192.0.2.61"));
        try
        {
            Assert.False(form.ApplyCopySelectionEntry(Station("hw-copy-station-03", "192.0.2.61"))); // new object = stale

            Assert.Null(Contexts(form)[0].Tail);
            Assert.Equal(TabSelectionKind.Aircraft, Field<List<TabSelectionKind>>(form, "_tabSelectionKinds")[0]);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void SameVisibleTextDifferentIp_OpensAsDistinctTabs()
    {
        using var form = CreateOffscreenForm();
        var a = Station("hw-copy-station-03", "192.0.2.61");
        var b = Station("hw-copy-station-04", "192.0.2.62");
        var controller = OpenCopyWith(form, a, b);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(a));
            Invoke(form, "CreateBlankTab");
            Assert.True(form.ApplyCopySelectionEntry(b));

            var contexts = Contexts(form);
            Assert.Equal(1, Field<int>(form, "_activeTabIndex"));   // no dupe-tail switch back to tab 0
            Assert.Equal("192.0.2.61", contexts[0].TargetIp);
            Assert.Equal("192.0.2.62", contexts[1].TargetIp);
            Assert.Equal(contexts[0].Tail, contexts[1].Tail);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void SameIpAlreadyOpen_SwitchesToThatTab()
    {
        using var form = CreateOffscreenForm();
        var a = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, a);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(a));
            Invoke(form, "CreateBlankTab");
            Assert.Equal(1, Field<int>(form, "_activeTabIndex"));

            Assert.True(form.ApplyCopySelectionEntry(a));

            Assert.Equal(0, Field<int>(form, "_activeTabIndex"));
            Assert.Null(Contexts(form)[1].Tail); // blank tab untouched
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void AircraftSelectionIntoFormerCopyTab_RestoresQuickLinks()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Assert.False(Control<Button>(form, "dplButton").Visible);

            var aircraft = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
            Field<List<TailEntry>>(form, "_allEntries").Add(aircraft);
            Assert.True(form.ApplyFleetSelectionEntry(aircraft));

            Assert.Equal(TabSelectionKind.Aircraft, Field<List<TabSelectionKind>>(form, "_tabSelectionKinds")[0]);
            Assert.True(Control<Button>(form, "dplButton").Visible);
        }
        finally
        {
            controller.Toggle();
        }
    }

    // 2026-09-11 (v8.0.1): a Copy selection tells the tab's connection it is a
    // copy station, so Connect starts VNC where the direct VNC button reaches
    // it; an aircraft selection into the same tab clears it again.
    [StaFact(Timeout = 30_000)]
    public void CopySelection_MarksTheConnectionAsACopyStationUntilAnAircraftReplacesIt()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.False(Contexts(form)[0].IsCopyStation);

            Assert.True(form.ApplyCopySelectionEntry(station));
            Assert.True(Contexts(form)[0].IsCopyStation);

            var aircraft = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
            Field<List<TailEntry>>(form, "_allEntries").Add(aircraft);
            Assert.True(form.ApplyFleetSelectionEntry(aircraft));

            Assert.False(Contexts(form)[0].IsCopyStation);
        }
        finally
        {
            controller.Toggle();
        }
    }

    // The owner chose to change only the start command, so an SSH-only row
    // (Remote Access SSH) is marked the same way as any other copy station.
    [StaFact(Timeout = 30_000)]
    public void SshOnlyCopySelection_AlsoMarksTheConnectionAsACopyStation()
    {
        using var form = CreateOffscreenForm();
        var station = new CopyStationEntry("LAB", "Rochester", "Copy station", "hw-copy-station-05", "192.0.2.65", "SSH");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));

            Assert.Equal(TabSelectionKind.CopySshOnly, Field<List<TabSelectionKind>>(form, "_tabSelectionKinds")[0]);
            Assert.True(Contexts(form)[0].IsCopyStation);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void TabSwitch_RestoresCopyTabHiddenAndAircraftTabVisible()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Invoke(form, "CreateBlankTab");
            var aircraft = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
            Field<List<TailEntry>>(form, "_allEntries").Add(aircraft);
            Assert.True(form.ApplyFleetSelectionEntry(aircraft));
            Assert.True(Control<Button>(form, "dplButton").Visible);

            Invoke(form, "SwitchTab", 0);
            Assert.False(Control<Button>(form, "dplButton").Visible);
            Assert.Equal("St. George, UT-Copy station", (Control<ComboBox>(form, "tailDropdown").SelectedItem as TailEntry)?.Tail);

            Invoke(form, "SwitchTab", 1);
            Assert.True(Control<Button>(form, "dplButton").Visible);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void LockedTab_SameCopyTarget_IsNoOpSuccess()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        var locked = LockActiveTab(form, station.VisibleIdentifier, station.Ip);
        try
        {
            // The active tab already represents this Copy row.
            Field<List<TailEntry?>>(form, "_tabSelectedCsvEntries")[0] =
                new TailEntry(station.VisibleIdentifier, string.Empty, station.Ip, station.DeviceType);
            var statusBefore = Control<Label>(form, "statusLabel").Text;

            Assert.True(form.ApplyCopySelectionEntry(station));

            Assert.True(locked.IsSelectionLocked);          // nothing reset the session
            Assert.Equal(statusBefore, Control<Label>(form, "statusLabel").Text);
        }
        finally
        {
            locked.StopPing();
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void LockedTab_DifferentTarget_IsRejectedWithoutChanges()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        var locked = LockActiveTab(form, "N100AA", "192.0.2.99");
        try
        {
            Assert.False(form.ApplyCopySelectionEntry(station));

            Assert.True(locked.IsSelectionLocked);
            Assert.Equal("N100AA", locked.Tail);
            Assert.Equal("192.0.2.99", locked.TargetIp);
            Assert.Null(Field<List<TailEntry?>>(form, "_tabSelectedCsvEntries")[0]);
            Assert.Equal(TabSelectionKind.Aircraft, Field<List<TabSelectionKind>>(form, "_tabSelectionKinds")[0]);
            Assert.Equal("Copy selection ignored because the active tab is busy.", Control<Label>(form, "statusLabel").Text);
        }
        finally
        {
            locked.StopPing();
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void OpeningCopy_ClosesFleetAndViceVersa()
    {
        using var form = CreateOffscreenForm();
        var fleet = Field<FleetTrackerController>(form, "_fleetTrackerController");
        var copy = Field<CopyStationController>(form, "_copyStationController");

        fleet.Toggle();
        copy.Toggle();
        Assert.True(copy.IsOpen);
        Assert.False(fleet.IsOpen);

        fleet.Toggle();
        Assert.True(fleet.IsOpen);
        Assert.False(copy.IsOpen);
        fleet.Toggle();
    }

    [StaFact(Timeout = 30_000)]
    public void GlobalPingObservation_UpdatesOpenCopyMonitor()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Invoke(form, "OnPingReplyObservedGlobal", "192.0.2.61", 12L);
            Application.DoEvents();

            var monitor = (ReachabilityMonitor<CopyStationEntry>)typeof(CompanionController<CopyStationEntry>)
                .GetProperty("MonitorCore", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(controller)!;
            Assert.Equal(FleetReachabilityStatus.Online, monitor.CurrentSnapshot.Rows[0].Status);
            Assert.Equal(ConnectionPhase.Idle, Contexts(form)[0].Phase);
        }
        finally
        {
            controller.Toggle();
        }
    }

    // ---- helpers ----

    private static Form1 CreateOffscreenForm()
    {
        var form = new Form1
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = true
        };
        form.Show();
        Application.DoEvents();
        return form;
    }

    // Publishes the entries into the Copy controller and opens the panel so
    // the monitor snapshot (used by ContainsEntry) holds these exact objects.
    private static CopyStationController OpenCopyWith(Form1 form, params CopyStationEntry[] entries)
    {
        var controller = Field<CopyStationController>(form, "_copyStationController");
        controller.UpdateInventory(entries);
        controller.Toggle();
        Assert.True(controller.IsOpen);
        return controller;
    }

    private static List<ConnectionContext> Contexts(Form1 form) => Field<List<ConnectionContext>>(form, "_contexts");

    // Makes the active tab's context selection-locked without any network:
    // a ConnectionContext built with a ping probe that never completes, so
    // StartPing() leaves IsPinging (and therefore IsSelectionLocked) true.
    // It is swapped into _contexts[0]; ActiveContext reads from that list, and
    // ApplyCopySelectionEntry's lock branches touch nothing else on the context.
    private static ConnectionContext LockActiveTab(Form1 form, string tail, string ip)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var processLauncher = new ProcessLauncherModule(messaging, new TestProcessStarter().Start);
        var context = new ConnectionContext(null, processLauncher, new PortManager(), pingProbe: new NeverCompletingPingProbe());
        context.SelectTail(tail, ip, isWindowsTail: true);
        context.StartPing();
        Assert.True(context.IsSelectionLocked);
        Contexts(form)[0] = context;
        return context;
    }

    private sealed class NeverCompletingPingProbe : IPingProbe
    {
        public Task<PingProbeReply?> SendPingAsync(string ip, int timeoutMs, TimeSpan? hardTimeout = null) =>
            new TaskCompletionSource<PingProbeReply?>().Task;
        public Task<bool> CheckPingAsync(string ip) => new TaskCompletionSource<bool>().Task;
        public Task<bool> CheckSshPortAsync(string ip, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> CheckRdpPortAsync(string ip, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private static T Field<T>(Form1 form, string name) =>
        (T)(typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 field '{name}' was not found.")).GetValue(form)!;

    private static T Control<T>(Form1 form, string name) where T : System.Windows.Forms.Control => Field<T>(form, name);

    private static object? Invoke(Form1 form, string method, params object[] args) =>
        (typeof(Form1).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 method '{method}' was not found."))
            .Invoke(form, args);
    [StaFact(Timeout = 30_000)]
    public void CopyTabVnc_UsesTheCopyStationPassword()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Field<TextBox>(form, "_copyStationPassBox").Text = "copy-station-secret";

            var creds = Assert.IsType<TheConnectorApp.CopyStations.CopyStationCredentials>(
                Invoke(form, "CurrentCopyStationCredentials"));

            Assert.Equal("copy-station-secret", creds.StationPassword);
            Assert.True((bool)typeof(Form1)
                .GetProperty("ActiveTabIsCopy", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(form)!);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void CopyTab_PutsVncNextToTheActionButton_AndAnAircraftTabPutsItBack()
    {
        using var form = CreateOffscreenForm();
        var vnc = Control<Button>(form, "vncButton");
        int homeLeft = vnc.Left;
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Invoke(form, "UpdateSessionButtons");

            // The slot the hidden Router button leaves free, right after the action button.
            Assert.Equal(Control<Button>(form, "routerButton").Left, vnc.Left);

            Invoke(form, "SetActiveTabSelectionKind", TheConnectorApp.TabSelectionKind.Aircraft);
            Invoke(form, "UpdateSessionButtons");

            Assert.Equal(homeLeft, vnc.Left);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void CopyTab_PutsShellNextToVnc_AndAnAircraftTabPutsItBack()
    {
        using var form = CreateOffscreenForm();
        var shell = Control<Button>(form, "shellButton");
        int homeLeft = shell.Left;
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Invoke(form, "UpdateSessionButtons");

            // Right after VNC, which sits in Router's slot: FTP's slot.
            Assert.Equal(Control<Button>(form, "ftpButton").Left, shell.Left);

            Invoke(form, "SetActiveTabSelectionKind", TheConnectorApp.TabSelectionKind.Aircraft);
            Invoke(form, "UpdateSessionButtons");

            Assert.Equal(homeLeft, shell.Left);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void CopyTab_VncWithoutSsh_OpensVncStraightToTheStation()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            var display = UseTestMessaging(form);
            var starter = new TestProcessStarter();
            SwapInIdleContext(form, station, starter, isWindowsTail: false);
            Field<TextBox>(form, "_copyStationPassBox").Text = "copy-station-secret";

            Invoke(form, "VncButton_Click", null!, EventArgs.Empty);

            // Like Router, VNC needs no SSH session on a Copy tab.
            Assert.DoesNotContain(display.Calls, call => call.Title == "Connection Required");
            var session = System.IO.File.ReadAllText(Assert.Single(starter.Calls).FileName);
            Assert.Contains("host=192.0.2.61", session);
            Assert.Contains("port=5901", session);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void CopyTab_Connect_UsesSshWithTheCopyStationLogin()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            var display = UseTestMessaging(form);
            var starter = new TestProcessStarter();
            SwapInIdleContext(form, station, starter, isWindowsTail: false);
            // No Copy Station login, so the SSH route stops at its own message.
            Field<TextBox>(form, "_copyStationUserBox").Text = string.Empty;
            Field<TextBox>(form, "_copyStationPassBox").Text = string.Empty;
            SetActionState(form, "Connect");

            Invoke(form, "ActionButton_Click", null!, EventArgs.Empty);

            // Connect on a non-Windows copy station is SSH, not VNC.
            Assert.Contains(display.Calls, call => call.Title == "Copy Station Credentials Required");
            Assert.Empty(starter.Calls);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void CopyTab_SshRow_IsASshOnlyCopyTab_AndAVncRowIsNot()
    {
        using var form = CreateOffscreenForm();
        var lab = new CopyStationEntry("LAB", "Rochester", "Copy station", "hw-copy-station-05", "192.0.2.70", "SSH");
        var remote = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, lab, remote);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(lab));
            // Still a Copy tab (Copy Station login, Copy quick links), marked SSH only.
            Assert.True(PrivateBool(form, "ActiveTabIsCopy"));
            Assert.True(PrivateBool(form, "ActiveTabIsSshOnlyCopy"));

            Assert.True(form.ApplyCopySelectionEntry(remote));
            Assert.True(PrivateBool(form, "ActiveTabIsCopy"));
            Assert.False(PrivateBool(form, "ActiveTabIsSshOnlyCopy"));
        }
        finally
        {
            controller.Toggle();
        }
    }

    private static bool PrivateBool(Form1 form, string property) =>
        (bool)(typeof(Form1).GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 property '{property}' was not found.")).GetValue(form)!;

    // Replaces Form1's messaging so an info or error box is recorded, never shown.
    private static TestMessageDisplay UseTestMessaging(Form1 form)
    {
        var display = new TestMessageDisplay();
        (typeof(Form1).GetField("_messagingModule", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Form1 field '_messagingModule' was not found."))
            .SetValue(form, new MessagingModule(null, display));
        return display;
    }

    // Swaps a network-free context into the active tab: its processes go to
    // the given starter, its ping never runs, and it carries the station type
    // a finished ping would have detected.
    private static ConnectionContext SwapInIdleContext(
        Form1 form, CopyStationEntry station, TestProcessStarter starter, bool isWindowsTail)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var context = new ConnectionContext(
            null,
            new ProcessLauncherModule(messaging, starter.Start),
            new PortManager(),
            pingProbe: new NeverCompletingPingProbe());
        context.SelectTail(station.VisibleIdentifier, station.Ip, isWindowsTail);
        Contexts(form)[0] = context;
        return context;
    }

    private static void SetActionState(Form1 form, string state)
    {
        var type = typeof(Form1).GetNestedType("ActionState", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Form1.ActionState was not found.");
        Invoke(form, "SetActionState", Enum.Parse(type, state));
    }

    // 2026-09-11 (v8.0.2): the owner dropped the Guide link, whose Confluence
    // page moves too often, and its Atlassian logo. Beaver alone takes the
    // first quick-link slot.
    [StaFact(Timeout = 30_000)]
    public void CopyTab_ShowsOnlyBeaverInTheFirstQuickLinkSlot()
    {
        using var form = CreateOffscreenForm();
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));

            var beaver = Field<Button>(form, "_copyBeaverButton");
            Assert.True(beaver.Visible);
            Assert.Equal("Beaver", beaver.Text);
            // The slot the hidden DPL button leaves free.
            Assert.Equal(Control<Button>(form, "dplButton").Bounds, beaver.Bounds);
            Assert.False(Control<Button>(form, "dplButton").Visible);
            // No Guide button is left anywhere on the main panel.
            foreach (System.Windows.Forms.Control control in Field<System.Windows.Forms.Control>(form, "mainPanel").Controls)
            {
                Assert.NotEqual("Guide", control.Text);
            }
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void AircraftTab_HidesBeaver()
    {
        using var form = CreateOffscreenForm();
        Assert.False(Field<Button>(form, "_copyBeaverButton").Visible);   // nothing selected yet
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            var aircraft = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
            Field<List<TailEntry>>(form, "_allEntries").Add(aircraft);
            Assert.True(form.ApplyFleetSelectionEntry(aircraft));

            Assert.False(Field<Button>(form, "_copyBeaverButton").Visible);
            Assert.True(Control<Button>(form, "dplButton").Visible);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void Beaver_OpensItsLinkInTheDefaultBrowser()
    {
        using var form = CreateOffscreenForm();
        // Swap Form1's launcher for a recording one so no real browser opens.
        var starter = new TestProcessStarter();
        (typeof(Form1).GetField("_processLauncher", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Form1 field '_processLauncher' was not found."))
            .SetValue(form, new ProcessLauncherModule(new MessagingModule(null, new TestMessageDisplay()), starter.Start));
        var station = Station("hw-copy-station-03", "192.0.2.61");
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));

            Field<Button>(form, "_copyBeaverButton").PerformClick();

            Assert.Equal(
                new List<string> { TheConnectorApp.CopyStations.CopyStationLinks.BeaverUrl },
                starter.StartInfos.ConvertAll(info => info.FileName));
            Assert.All(starter.StartInfos, info => Assert.True(info.UseShellExecute));
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void Beaver_ShowsItsIconLikeTheOtherQuickLinks()
    {
        using var form = CreateOffscreenForm();
        var beaver = Field<Button>(form, "_copyBeaverButton");
        var flightAware = Control<Button>(form, "flightAwareButton");

        Assert.NotNull(beaver.Image);
        // The same small left-hand glyph as the other quick links.
        Assert.Equal(flightAware.ImageAlign, beaver.ImageAlign);
        Assert.Equal(flightAware.TextImageRelation, beaver.TextImageRelation);
        Assert.True(beaver.Image!.Height <= beaver.Height);
    }
}
