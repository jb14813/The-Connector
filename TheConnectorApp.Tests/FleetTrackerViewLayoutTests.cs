using System.Drawing;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class FleetTrackerViewLayoutTests
{
    [Theory]
    [InlineData(96, 24, 6)]
    [InlineData(144, 36, 9)]
    [InlineData(192, 48, 12)]
    public void Scale_PreservesNativeRowAndMarginMetrics(int dpi, int rowHeight, int margin)
    {
        Assert.Equal(rowHeight, FleetTrackerViewLayout.RowHeight(dpi));
        Assert.Equal(margin, FleetTrackerViewLayout.Margin(dpi));
    }

    [Fact]
    public void GetColumns_AtNativeWidthPreservesTailSerialIpAndPingWidths()
    {
        var columns = FleetTrackerViewLayout.GetColumns(clientWidth: 300, dpi: 96);

        Assert.Equal(new Rectangle(24, 0, 78, 24), columns.Tail);
        Assert.Equal(new Rectangle(102, 0, 52, 24), columns.Serial);
        Assert.Equal(new Rectangle(154, 0, 96, 24), columns.Ip);
        Assert.Equal(new Rectangle(250, 0, 50, 24), columns.Ping);
    }

    [Fact]
    public void GetColumns_WhenNarrowPreservesMinimumPingAndIpWidths()
    {
        var columns = FleetTrackerViewLayout.GetColumns(clientWidth: 244, dpi: 96);

        Assert.Equal(48, columns.Ip.Width);
        Assert.Equal(42, columns.Ping.Width);
        Assert.Equal(244, columns.Ping.Right);
    }

    [Theory]
    [InlineData(5, 0, -1)]
    [InlineData(6, 0, 0)]
    [InlineData(29, 0, 0)]
    [InlineData(30, 0, 1)]
    [InlineData(6, 48, 2)]
    [InlineData(1000, 0, -1)]
    public void HitTestRow_UsesMarginRowHeightAndScroll(
        int clientY,
        int scrollY,
        int expectedRow)
    {
        Assert.Equal(
            expectedRow,
            FleetTrackerViewLayout.HitTestRow(clientY, scrollY, rowCount: 4, dpi: 96));
    }

    [Fact]
    public void MaximumScroll_UsesRowsPlusTopAndBottomMargins()
    {
        Assert.Equal(52, FleetTrackerViewLayout.MaximumScroll(rowCount: 10, clientHeight: 200, dpi: 96));
        Assert.Equal(0, FleetTrackerViewLayout.MaximumScroll(rowCount: 4, clientHeight: 200, dpi: 96));
    }
}
