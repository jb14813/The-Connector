using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests;

[Collection(CredentialStoreTestCollection.Name)]
public sealed class Form1FleetIntegrationTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    [StaFact(Timeout = 30_000)]
    public void UnassignedDevices_ReachFleetAndKeepTheirOwnAssetIdAcrossTabSwitches()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path,
                "AssociatedTailNumber,IPAddress,AssetID,DeviceStatus,ReservationPlane\n" +
                "N/A,192.0.2.241,24835,In-Transit,N97413\n" +
                ",192.0.2.242,31806,Reserved,N20932\n");
            var entries = TailEntry.LoadFromCsv(path);
            Assert.Equal(2, entries.Count);
            using var form = CreateOffscreenForm();
            Assert.True(InvokeReload(form, entries, TailReloadMode.StartupPopulate));
            var controller = GetController(form);
            controller.Toggle();
            try
            {
                Assert.Equal(2, GetMonitor(controller).CurrentSnapshot.Rows.Count);
                var first = Assert.Single(entries, e => e.AssetId == "24835");
                var second = Assert.Single(entries, e => e.AssetId == "31806");
                Assert.True(form.ApplyFleetSelectionEntry(first));
                typeof(Form1).GetMethod("CreateBlankTab", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(form, null);
                Assert.True(form.ApplyFleetSelectionEntry(second));
                foreach (var (index, assetId, ip) in new[]
                {
                    (0, "24835", "192.0.2.241"), (1, "31806", "192.0.2.242"), (0, "24835", "192.0.2.241")
                })
                {
                    typeof(Form1).GetMethod("SwitchTab", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(form, [index]);
                    Assert.Equal(ip, GetContexts(form)[index].TargetIp);
                    var current = Assert.IsType<TailEntry>(GetField("_currentTailEntry").GetValue(form));
                    Assert.Equal(assetId, current.AssetId);
                    var label = typeof(Form1).GetMethod("ComputeTabDisplayLabel", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(form, [GetContexts(form)[index], index]);
                    Assert.Equal(assetId, label);
                }
            }
            finally { if (controller.IsOpen) controller.Toggle(); }
        }
        finally { System.IO.File.Delete(path); }
    }

    [StaFact(Timeout = 30_000)]
    public void DirectCurrentEntrySelection_UsesExistingPingReadyPathWithoutStartingPing()
    {
        using var form = CreateOffscreenForm();
        var entry = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
        var inventory = GetInventory(form);
        inventory.Clear();
        inventory.Add(entry);

        bool applied = form.ApplyFleetSelectionEntry(entry);

        var context = GetContexts(form)[0];
        Assert.True(applied);
        Assert.Equal("N100AA", context.Tail);
        Assert.Equal("192.0.2.41", context.TargetIp);
        Assert.Equal(ConnectionPhase.Idle, context.Phase);
        Assert.False(context.IsPinging);
        Assert.Same(entry, GetField("_currentTailEntry").GetValue(form));
    }

    [StaFact(Timeout = 30_000)]
    public void DirectStaleEntrySelection_IsIgnoredWithoutMutatingActiveTab()
    {
        using var form = CreateOffscreenForm();
        var current = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
        var stale = new TailEntry("N200AA", "SN-200", "192.0.2.42", "Terminal");
        var inventory = GetInventory(form);
        inventory.Clear();
        inventory.Add(current);

        bool applied = form.ApplyFleetSelectionEntry(stale);

        var context = GetContexts(form)[0];
        Assert.False(applied);
        Assert.Null(context.Tail);
        Assert.Null(context.TargetIp);
    }

    [StaFact(Timeout = 30_000)]
    public void IsWindowsTail_UsesActiveContextEffectiveProtocolInsteadOfCsvShape()
    {
        using var form = CreateOffscreenForm();
        var csvEntry = new TailEntry(
            "RDP-CANDIDATE",
            "LEGACY-RDP-SERIAL",
            "192.0.2.104",
            "Terminal");
        GetField("_currentTailEntry").SetValue(form, csvEntry);
        var context = GetContexts(form)[0];
        context.SelectTail(
            csvEntry.Tail,
            csvEntry.Ip,
            isWindowsTail: false);

        bool effectiveWindowsTail = Assert.IsType<bool>(
            typeof(Form1)
                .GetProperty("IsWindowsTail", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(form));

        Assert.False(csvEntry.IsSnSerial);
        Assert.False(effectiveWindowsTail);
    }

    [StaFact(Timeout = 30_000)]
    public void ReloadPublishesInventoryBeforeManualOverrideEarlyReturn()
    {
        using var form = CreateOffscreenForm();
        var context = GetContexts(form)[0];
        context.SelectTailWithManualOverride("CUSTOM", "192.0.2.90", isWindowsTail: false);
        var fresh = new List<TailEntry>
        {
            new("N300AA", "SN-300", "192.0.2.43", "Terminal"),
            new("N400AA", "SN-400", "192.0.2.44", "Terminal")
        };

        bool applied = InvokeReload(form, fresh, TailReloadMode.ManualActiveTabApply);
        var controller = GetController(form);
        controller.Toggle();
        try
        {
            var snapshot = GetMonitor(controller).CurrentSnapshot;
            Assert.True(applied);
            Assert.Equal(2, snapshot.Rows.Count);
            Assert.Same(fresh[0], snapshot.Rows[0].Entry);
            Assert.Same(fresh[1], snapshot.Rows[1].Entry);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void BackgroundContextSuccessfulPingUpdatesOpenFleet()
    {
        using var form = CreateOffscreenForm();
        var entry = new TailEntry("N500AA", "SN-500", "192.0.2.41", "Terminal");
        Assert.True(InvokeReload(form, [entry], TailReloadMode.StartupPopulate));
        var controller = GetController(form);
        controller.Toggle();

        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var processLauncher = new ProcessLauncherModule(messaging, new TestProcessStarter().Start);
        using var background = new ConnectionContext(
            null,
            processLauncher,
            new PortManager(),
            pingProbe: new ImmediateOnlinePingProbe());
        Invoke(form, "SubscribeGlobal", background);
        try
        {
            background.SelectTail("N500AA", "192.0.2.41", false);
            background.StartPing();

            var row = Assert.Single(GetMonitor(controller).CurrentSnapshot.Rows);
            Assert.Equal(FleetReachabilityStatus.Online, row.Status);
            Assert.Equal(41, row.LatencyMs);
            Assert.NotSame(GetContexts(form)[0], background);
        }
        finally
        {
            Invoke(form, "UnsubscribeGlobal", background);
            if (controller.IsOpen)
            {
                controller.Toggle();
            }
        }
    }

    [StaFact(Timeout = 30_000)]
    public void SwitchTab_RestoresEachDetectedProtocolStatusWithoutChangingConnectButton()
    {
        using var form = CreateOffscreenForm();
        var button = Assert.IsType<Button>(GetField("actionButton").GetValue(form));
        var originalButtonBounds = button.Bounds;
        var status = Assert.IsType<Label>(GetField("statusLabel").GetValue(form));
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new ProcessLauncherModule(messaging, new TestProcessStarter().Start);
        using var ssh = new ConnectionContext(null, launcher, new PortManager(),
            pingProbe: new ImmediateProtocolPingProbe(sshReady: true, rdpReady: false));
        using var rdp = new ConnectionContext(null, launcher, new PortManager(),
            pingProbe: new ImmediateProtocolPingProbe(sshReady: false, rdpReady: true));
        ssh.SelectTail("SSH-WINNER", "192.0.2.102", isWindowsTail: true);
        rdp.SelectTail("RDP-WINNER", "192.0.2.103", isWindowsTail: true);
        ssh.StartPing();
        rdp.StartPing();
        foreach (var ctx in new[] { ssh, rdp })
        {
            GetContexts(form).Add(ctx);
            Assert.IsType<List<TailEntry?>>(GetField("_tabOverrideEntries").GetValue(form)).Add(null);
            Assert.IsType<List<TailEntry?>>(GetField("_tabSelectedCsvEntries").GetValue(form)).Add(null);
        }

        foreach (var (index, text) in new[] { (1, "SSH Ready"), (2, "RDP Ready"), (1, "SSH Ready") })
        {
            typeof(Form1).GetMethod("SwitchTab", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, [index]);

            Assert.Equal(text, status.Text);
            Assert.Equal(Color.Green, status.ForeColor);
            Assert.Equal("Connect", button.Text);
            Assert.True(button.Enabled);
            Assert.Equal(originalButtonBounds, button.Bounds);
        }
    }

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

    private static List<TailEntry> GetInventory(Form1 form) =>
        Assert.IsType<List<TailEntry>>(GetField("_allEntries").GetValue(form));

    private static List<ConnectionContext> GetContexts(Form1 form) =>
        Assert.IsType<List<ConnectionContext>>(GetField("_contexts").GetValue(form));

    private static FleetTrackerController GetController(Form1 form) =>
        Assert.IsType<FleetTrackerController>(GetField("_fleetTrackerController").GetValue(form));

    private static FleetMonitor GetMonitor(FleetTrackerController controller) =>
        Assert.IsType<FleetMonitor>(
            typeof(FleetTrackerController)
                .GetField("_monitor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(controller));

    private static bool InvokeReload(Form1 form, List<TailEntry> entries, TailReloadMode mode) =>
        Assert.IsType<bool>(
            typeof(Form1)
                .GetMethod("TryReloadTails", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, [true, mode, entries]));

    private static void Invoke(Form1 form, string methodName, ConnectionContext context) =>
        typeof(Form1)
            .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(form, [context]);

    private static FieldInfo GetField(string name) =>
        typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"Form1 field '{name}' was not found.");
}
