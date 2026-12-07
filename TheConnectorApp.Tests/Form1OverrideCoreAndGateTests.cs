using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using TheConnectorApp;
using TheConnectorApp.CopyStations;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests;

// The per-tab Quick Link gate (spec §9): set only by a Copy selection, reset by
// every other selection writer. Copy selections go through the standard
// TrySelectCsvTailEntry path (v7.9.4), never the tail-override edit path.
[Collection(CredentialStoreTestCollection.Name)]
public sealed class Form1OverrideCoreAndGateTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    private static CopyStationEntry Station(string name = "hw-copy-station-03", string ip = "192.0.2.50") =>
        new("SGU", "St. George, UT", "Copy station", name, ip, "VNC");

    [StaFact(Timeout = 30_000)]
    public void CopySelection_UsesStandardSelectionPathNotTheOverrideEditor()
    {
        using var form = CreateOffscreenForm();
        var station = Station();
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));

            var context = Contexts(form)[0];
            Assert.Equal("St. George, UT-Copy station", context.Tail);
            Assert.Equal("192.0.2.50", context.TargetIp);
            Assert.True(context.IsWindowsTail);            // empty serial = Penta seed; RDP-vs-SSH race decides later
            Assert.False(context.HasManualTailOverride);   // NOT the custom/override path
            Assert.Null(Field<List<TailEntry?>>(form, "_tabOverrideEntries")[0]);
            var cached = Assert.IsType<TailEntry>(Field<List<TailEntry?>>(form, "_tabSelectedCsvEntries")[0]);
            Assert.Equal(string.Empty, cached.Serial);
            Assert.Same(cached, Field<TailEntry?>(form, "_currentTailEntry"));
            var dropdown = Control<ComboBox>(form, "tailDropdown");
            Assert.True(dropdown.Visible);
            Assert.Equal("St. George, UT-Copy station", (dropdown.SelectedItem as TailEntry)?.Tail);
            Assert.False(Control<TextBox>(form, "tailEditBox").Visible);
            Assert.Equal("192.0.2.50", Control<TextBox>(form, "ipBox").Text);
            Assert.DoesNotContain(Field<List<TailEntry>>(form, "_allEntries"), e => ReferenceEquals(e, cached));
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void Gate_HidesQuickLinksAsIfNoTailSelected()
    {
        using var form = CreateOffscreenForm();
        var station = Station();
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Assert.Equal(TabSelectionKind.Copy, Field<List<TabSelectionKind>>(form, "_tabSelectionKinds")[0]);

            foreach (var name in new[] { "dplButton", "evmxButton", "mxoButton", "pclButton", "assetPandaButton", "meridianButton", "flightAwareButton", "logsButton" })
            {
                var button = Control<Button>(form, name);
                Assert.False(button.Visible, name);
                Assert.False(button.Enabled, name);
            }
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void GateList_StaysParallelAcrossTabCreateAndClose()
    {
        using var form = CreateOffscreenForm();
        var gates = Field<List<TabSelectionKind>>(form, "_tabSelectionKinds");
        Assert.Single(gates);

        Invoke(form, "CreateBlankTab");
        Assert.Equal(2, gates.Count);
        Invoke(form, "SetActiveTabSelectionKind", TabSelectionKind.Copy);
        Assert.Equal(TabSelectionKind.Copy, gates[1]);

        Invoke(form, "CloseTab", 1);
        Assert.Single(gates);
        Assert.Equal(TabSelectionKind.Aircraft, gates[0]);
    }

    [StaFact(Timeout = 30_000)]
    public void FleetSelection_ResetsGate()
    {
        using var form = CreateOffscreenForm();
        Invoke(form, "SetActiveTabSelectionKind", TabSelectionKind.Copy);
        var entry = new TailEntry("N100AA", "SN-100", "192.0.2.41", "Terminal");
        Field<List<TailEntry>>(form, "_allEntries").Add(entry);

        Assert.True(form.ApplyFleetSelectionEntry(entry));

        Assert.False(ActiveTabIsCopy(form));
        Assert.True(Control<Button>(form, "dplButton").Visible);
    }

    [StaFact(Timeout = 30_000)]
    public void IpOverrideCommit_ResetsGate()
    {
        using var form = CreateOffscreenForm();
        var station = Station();
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Assert.False(Control<Button>(form, "dplButton").Visible);

            // User edits the IP box on the Copy tab and commits (spec §9: IP override is not a Copy input).
            var ipBox = Control<TextBox>(form, "ipBox");
            ipBox.ReadOnly = false;
            ipBox.Text = "192.0.2.51";
            Invoke(form, "CommitIpEdit");

            Assert.False(ActiveTabIsCopy(form));
            Assert.Equal("192.0.2.51", Contexts(form)[0].TargetIp);
            Assert.True(Control<Button>(form, "dplButton").Visible);
        }
        finally
        {
            controller.Toggle();
        }
    }

    [StaFact(Timeout = 30_000)]
    public void TypedOverrideCommit_ResetsGate()
    {
        using var form = CreateOffscreenForm();
        var station = Station();
        var controller = OpenCopyWith(form, station);
        try
        {
            Assert.True(form.ApplyCopySelectionEntry(station));
            Assert.True(ActiveTabIsCopy(form));

            // Simulate the user editing the tail text and committing the typed path.
            Control<TextBox>(form, "tailEditBox").ReadOnly = false;
            Control<TextBox>(form, "tailEditBox").Text = "N777AA";
            Control<TextBox>(form, "serialEditBox").Text = "";
            Field<bool>(form, "_tailEditModeActive", set: true, value: true);
            Invoke(form, "CommitTailEditCore");

            Assert.False(ActiveTabIsCopy(form));
            Assert.Equal("N777AA", Contexts(form)[0].Tail);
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

    private static CopyStationController OpenCopyWith(Form1 form, params CopyStationEntry[] entries)
    {
        var controller = Field<CopyStationController>(form, "_copyStationController");
        controller.UpdateInventory(entries);
        controller.Toggle();
        Assert.True(controller.IsOpen);
        return controller;
    }

    private static List<ConnectionContext> Contexts(Form1 form) => Field<List<ConnectionContext>>(form, "_contexts");

    // ActiveTabIsCopy is a property, so reflection needs GetProperty here.
    private static bool ActiveTabIsCopy(Form1 form) =>
        (bool)typeof(Form1)
            .GetProperty("ActiveTabIsCopy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(form)!;

    private static T Field<T>(Form1 form, string name, bool set = false, T? value = default)
    {
        var field = typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 field '{name}' was not found.");
        if (set) { field.SetValue(form, value); return value!; }
        return (T)field.GetValue(form)!;
    }

    private static T Control<T>(Form1 form, string name) where T : System.Windows.Forms.Control => Field<T>(form, name);

    private static object? Invoke(Form1 form, string method, params object[] args) =>
        (typeof(Form1).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 method '{method}' was not found."))
            .Invoke(form, args);
}
