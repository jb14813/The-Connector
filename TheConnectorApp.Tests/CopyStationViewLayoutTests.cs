using System.Collections.Generic;
using System.Linq;
using TheConnectorApp;
using TheConnectorApp.CopyStations;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class CopyStationViewLayoutTests
{
    internal static ReachabilitySnapshot<CopyStationEntry> NineRowSnapshot()
    {
        var entries = CopyStationCsvParser.Sort(
        [
            new CopyStationEntry("SGU", "St. George, UT", "Windows workstation", "sgu-imgwork01", "10.32.4.18", "RDP"),
            new CopyStationEntry("SGU", "St. George, UT", "Copy station", "hw-copy-station-03", "10.32.4.15", "VNC"),
            new CopyStationEntry("SGU", "St. George, UT", "Copy station", "hw-copy-station-04", "10.32.4.13", "VNC"),
            new CopyStationEntry("BUY", "Burlington, NC", "Windows workstation", "buy-imgwork01", "10.64.64.5", "RDP"),
            new CopyStationEntry("BUY", "Burlington, NC", "Copy station", "hw-copy-station-07", "10.64.64.7", "VNC"),
            new CopyStationEntry("HDC", "Hammond, LA", "Windows workstation", "hdc-imgwork01", "10.36.36.6", "RDP"),
            new CopyStationEntry("HDC", "Hammond, LA", "Copy station", "hw-copy-station-09", "10.36.36.5", "VNC"),
            new CopyStationEntry("SXK", "Sioux Center, IA", "Windows workstation", "sxk-imgwork01", "10.37.37.6", "RDP"),
            new CopyStationEntry("SXK", "Sioux Center, IA", "Copy station", "hw-copy-station-10", "10.37.37.8", "VNC"),
        ]);
        var rows = entries
            .Select(entry => new ReachabilityRow<CopyStationEntry>(entry, FleetReachabilityStatus.Unknown, FleetReachabilityStatus.Unknown, null))
            .ToList();
        return new ReachabilitySnapshot<CopyStationEntry>(rows, 1);
    }

    [Fact]
    public void BuildLines_NineRows_ProducesFourHeadersInLocationOrder()
    {
        var lines = CopyStationViewLayout.BuildLines(NineRowSnapshot());

        Assert.Equal(13, lines.Count);
        Assert.Equal(
            ["BUY - Burlington, NC", "HDC - Hammond, LA", "SGU - St. George, UT", "SXK - Sioux Center, IA"],
            lines.Where(line => line.Kind == CopyStationLineKind.Header).Select(line => line.Header));
        Assert.Equal([0, 3, 6, 10], lines.Select((line, index) => (line, index))
            .Where(item => item.line.Kind == CopyStationLineKind.Header).Select(item => item.index));
    }

    [Fact]
    public void BuildLines_EmptySnapshot_ProducesNoLines()
    {
        Assert.Empty(CopyStationViewLayout.BuildLines(ReachabilitySnapshot<CopyStationEntry>.Empty));
    }

    [Fact]
    public void HitTestLine_MapsFirstDeviceLineBelowHeader()
    {
        int dpi = 96;
        int y = CopyStationViewLayout.Margin(dpi) + FleetTrackerViewLayout.RowHeight(dpi) + 1; // second line
        Assert.Equal(1, CopyStationViewLayout.HitTestLine(y, 0, 13, dpi));
        Assert.Equal(-1, CopyStationViewLayout.HitTestLine(0, 0, 13, dpi));
    }

    // House pattern (AutoRefreshGatesTests): internal enums cannot be public
    // theory parameters (CS0051), so pass ints and cast in the body.
    [Theory]
    [InlineData((int)FleetReachabilityStatus.Online, "Online")]
    [InlineData((int)FleetReachabilityStatus.Offline, "Offline")]
    [InlineData((int)FleetReachabilityStatus.Checking, "Checking")]
    [InlineData((int)FleetReachabilityStatus.Unknown, "Unknown")]
    [InlineData((int)FleetReachabilityStatus.InvalidIp, "Bad IP")]
    public void StatusText_CoversEveryStatus(int status, string expected)
    {
        Assert.Equal(expected, CopyStationViewLayout.StatusText((FleetReachabilityStatus)status));
    }

    [Fact]
    public void GetColumns_AtFleetWidth_IpAndPingAreAdjacentAndPingKeepsMinimum()
    {
        var columns = CopyStationViewLayout.GetColumns(300, 96);
        Assert.Equal(24, columns.DeviceName.Left);
        Assert.Equal(columns.DeviceName.Right, columns.Ip.Left);
        Assert.Equal(columns.Ip.Right, columns.Ping.Left);            // no gap between IP and ping
        Assert.True(columns.Ping.Width >= FleetTrackerViewLayout.Scale(42, 96));
        Assert.Equal(300, columns.Ping.Right);
    }

    [Fact]
    public void GetColumns_NarrowPanel_ShrinksIpNotBelowFloor()
    {
        var columns = CopyStationViewLayout.GetColumns(260, 96); // dock minimum is 240; never narrower
        Assert.True(columns.Ip.Width >= FleetTrackerViewLayout.Scale(48, 96));
        Assert.True(columns.Ping.Width >= FleetTrackerViewLayout.Scale(42, 96));
    }
}
