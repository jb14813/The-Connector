using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class FleetTrackerFormTests
{
    [StaFact]
    public void AssignmentTooltip_SurvivesPingUpdatesAndClearsWhenInventoryRemovesDevice()
    {
        using var form = new FleetTrackerForm();
        var entry = new TailEntry("N/A", "N/A", "192.0.2.10", "WiFi Routers", "24835",
            deviceStatus: "In-Transit", reservationPlane: "N97413");
        var snapshot = new FleetMonitorSnapshot(
            [new FleetRowSnapshot(entry, FleetReachabilityStatus.Unknown, FleetReachabilityStatus.Unknown, null)]);
        form.UpdateSnapshot(snapshot);
        InvokeMouse(form, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, 30,
            FleetTrackerViewLayout.Margin(form.DeviceDpi) + 1, 0));
        var tooltip = Assert.IsType<ToolTip>(typeof(FleetTrackerForm)
            .GetField("_rowToolTip", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form));
        Assert.Equal("24835 (In-Transit; Reserved: N97413)", tooltip.GetToolTip(form));

        form.UpdateSnapshot(snapshot);
        Assert.Equal("24835 (In-Transit; Reserved: N97413)", tooltip.GetToolTip(form));
        form.UpdateSnapshot(FleetMonitorSnapshot.Empty);
        Assert.Equal(string.Empty, tooltip.GetToolTip(form));
    }

    [Fact]
    public void UnassignedDeviceLabels_ShowAssetIdAndDestinationWithoutReplacingARealSerial()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path,
                "AssociatedTailNumber,AssociatedSerialNumber,IPAddress,AssetID,DeviceStatus,ReservationPlane\n" +
                "N/A,N/A,192.0.2.10,24835,In-Transit,N97413\n" +
                "N/A,SN-005,192.0.2.11,24836,Reserved,N54015\n");
            var entries = TailEntry.LoadFromCsv(path);
            var first = Assert.Single(entries, entry => entry.AssetId == "24835");
            var second = Assert.Single(entries, entry => entry.AssetId == "24836");
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var tail = typeof(FleetTrackerForm).GetMethod("VisibleTail", flags)!;
            var secondary = typeof(FleetTrackerForm).GetMethod("VisibleSerial", flags)!;
            Assert.Equal("24835", tail.Invoke(null, [first]));
            Assert.Equal("N97413", secondary.Invoke(null, [first]));
            Assert.Equal("SN-005", secondary.Invoke(null, [second]));
        }
        finally { System.IO.File.Delete(path); }
    }

    [StaFact]
    public void CreatingHandle_RequestsRoundedDwmCorners_WhenSupported()
    {
        using var form = new FleetTrackerForm();

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        int result = DwmGetWindowAttribute(
            form.Handle,
            dwAttribute: 33,
            out int preference,
            Marshal.SizeOf<int>());

        Assert.Equal(0, result);
        Assert.Equal(2, preference);
    }

    [StaFact]
    public void Widths_PreservePreferredAndExistingMinimumAtCurrentDpi()
    {
        using var form = new FleetTrackerForm();

        Assert.Equal(FleetTrackerViewLayout.Scale(300, form.DeviceDpi), form.GetPreferredWidth(form.DeviceDpi));
        Assert.Equal(
            FleetTrackerViewLayout.Scale(FleetTrackerDockGeometry.MinimumSidecarWidth, form.DeviceDpi),
            form.GetMinimumWidth(form.DeviceDpi));
    }

    [StaFact]
    public void SingleClick_HighlightsRowWithoutRequestingSelection()
    {
        using var form = new FleetTrackerForm();
        var entry = new TailEntry("N100AA", "SN-100", "10.0.0.1", "Terminal");
        form.UpdateSnapshot(new FleetMonitorSnapshot(
        [
            new FleetRowSnapshot(
                entry,
                FleetReachabilityStatus.Unknown,
                FleetReachabilityStatus.Unknown,
                null)
        ]));
        int requested = 0;
        form.SelectionRequested += _ => requested++;

        InvokeMouse(form, "OnMouseDown", new MouseEventArgs(
            MouseButtons.Left,
            clicks: 1,
            x: 30,
            y: FleetTrackerViewLayout.Margin(form.DeviceDpi) + 1,
            delta: 0));

        Assert.Same(entry, GetSelectedEntry(form));
        Assert.Equal(0, requested);
    }

    private static void InvokeMouse(FleetTrackerForm form, string method, MouseEventArgs args) =>
        typeof(FleetTrackerForm)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(form, [args]);

    private static TailEntry? GetSelectedEntry(FleetTrackerForm form) =>
        (TailEntry?)typeof(FleetTrackerForm)
            .GetField("_selectedEntry", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(form);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        out int pvAttribute,
        int cbAttribute);
}
