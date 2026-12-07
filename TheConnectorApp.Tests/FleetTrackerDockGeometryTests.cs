using TheConnectorApp;
using Xunit;
using System.Drawing;

namespace TheConnectorApp.Tests;

public class FleetTrackerDockGeometryTests
{
    [Theory]
    [InlineData(96, 12, 60)]
    [InlineData(144, 18, 90)]
    public void TwoTabs_StayWithinWorkAreaAtBottomAndUseOnePhysicalDpiScale(int dpi, int width, int height)
    {
        var layout = FleetTrackerDockGeometry.Compute(new Rectangle(100, 820, 500, 300),
            new Rectangle(0, 0, 1400, 900), 360, false, 30, tabCount: 2, dpi: dpi);
        var second = FleetTrackerDockGeometry.PlaceAdjacentTab(layout.TabBounds, 1, dpi);
        Assert.Equal(width, layout.TabBounds.Width);
        Assert.Equal(height, layout.TabBounds.Height);
        Assert.False(layout.TabBounds.IntersectsWith(second));
        Assert.Equal(900, second.Bottom);
    }

    [Theory]
    [InlineData(96, 12, 60, 192)]
    [InlineData(144, 18, 90, 223)]
    public void AdjacentTabs_HaveLiteralNonoverlappingPhysicalBounds(int dpi, int width, int height, int secondY)
    {
        var method = typeof(FleetTrackerDockGeometry).GetMethod("PlaceAdjacentTab");
        Assert.NotNull(method);
        var first = new Rectangle(598, 130, width, height);
        var result = (Rectangle)method.Invoke(null, [first, 1, dpi])!;
        Assert.Equal(new Rectangle(598, secondY, width, height), result);
        Assert.False(first.IntersectsWith(result));
    }

    [Fact]
    public void Compute_OpenRight_WhenRightSideHasRoom()
    {
        var connector = new Rectangle(100, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1400, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 360, sidecarOpen: true);

        Assert.Equal(FleetTrackerDockSide.Right, layout.Side);
        Assert.Equal(connector.Right + FleetTrackerDockGeometry.DefaultTabSize.Width - FleetTrackerDockGeometry.TabOverlap, layout.SidecarBounds.X);
        Assert.Equal(connector.Right - FleetTrackerDockGeometry.TabOverlap, layout.TabBounds.X);
    }

    [Fact]
    public void Compute_OpenLeft_WhenRightSideIsConstrained()
    {
        var connector = new Rectangle(840, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1400, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 360, sidecarOpen: true);

        Assert.Equal(FleetTrackerDockSide.Left, layout.Side);
        Assert.Equal(connector.Left - FleetTrackerDockGeometry.DefaultTabSize.Width + FleetTrackerDockGeometry.TabOverlap - 360, layout.SidecarBounds.X);
        Assert.Equal(connector.Left - FleetTrackerDockGeometry.DefaultTabSize.Width + FleetTrackerDockGeometry.TabOverlap, layout.TabBounds.X);
    }

    [Fact]
    public void Compute_SidecarHeightMatchesConnectorVisibleHeight()
    {
        var connector = new Rectangle(100, 120, 500, 333);
        var workArea = new Rectangle(0, 0, 1400, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 360, sidecarOpen: true);

        Assert.Equal(connector.Height, layout.SidecarBounds.Height);
        Assert.Equal(connector.Top, layout.SidecarBounds.Y);
    }

    [Fact]
    public void Compute_PreservesSidecarWidth()
    {
        var connector = new Rectangle(100, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1400, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 415, sidecarOpen: true);

        Assert.Equal(415, layout.SidecarBounds.Width);
    }

    [Fact]
    public void Compute_OpenRight_WithInflatedSidecarWidth_KeepsTabOnConnectorEdge()
    {
        var connector = new Rectangle(0, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1000, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 2000, sidecarOpen: true);

        Assert.Equal(FleetTrackerDockSide.Right, layout.Side);
        Assert.Equal(connector.Right - FleetTrackerDockGeometry.TabOverlap, layout.TabBounds.X);
        Assert.Equal(layout.TabBounds.Right, layout.SidecarBounds.X);
        Assert.Equal(workArea.Right - layout.SidecarBounds.X, layout.SidecarBounds.Width);
    }

    [Fact]
    public void Compute_OpenRight_WhenSidecarIsClamped_DoesNotMoveTabToWorkAreaEdge()
    {
        var connector = new Rectangle(100, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1000, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 2000, sidecarOpen: true);

        Assert.Equal(FleetTrackerDockSide.Right, layout.Side);
        Assert.Equal(connector.Right - FleetTrackerDockGeometry.TabOverlap, layout.TabBounds.X);
        Assert.NotEqual(workArea.Left, layout.TabBounds.X);
        Assert.Equal(layout.TabBounds.Right, layout.SidecarBounds.X);
    }

    [Fact]
    public void Compute_OpenRight_WhenScaledMinimumExceedsAvailable_StillUsesMinimum()
    {
        var connector = new Rectangle(0, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1000, 900);

        var layout = FleetTrackerDockGeometry.Compute(
            connector,
            workArea,
            sidecarWidth: 504,
            sidecarOpen: true,
            minimumSidecarWidth: 504);

        Assert.Equal(FleetTrackerDockSide.Right, layout.Side);
        Assert.Equal(layout.TabBounds.Right, layout.SidecarBounds.X);
        Assert.Equal(504, layout.SidecarBounds.Width);
    }

    [Fact]
    public void Compute_OpenWhenNeitherSideFits_ChoosesSideWithMoreSpace()
    {
        var connector = new Rectangle(600, 100, 300, 300);
        var workArea = new Rectangle(0, 0, 1000, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 600, sidecarOpen: true);

        Assert.Equal(FleetTrackerDockSide.Left, layout.Side);
        Assert.Equal(0, layout.SidecarBounds.Left);
        Assert.Equal(590, layout.SidecarBounds.Width);
        Assert.Equal(590, layout.TabBounds.Left);
    }

    [Fact]
    public void Compute_OpenWhenNeitherSideFitsAndSpaceIsEqual_ChoosesRight()
    {
        var connector = new Rectangle(300, 100, 400, 300);
        var workArea = new Rectangle(0, 0, 1000, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 400, sidecarOpen: true);

        Assert.Equal(FleetTrackerDockSide.Right, layout.Side);
        Assert.Equal(698, layout.TabBounds.Left);
        Assert.Equal(710, layout.SidecarBounds.Left);
        Assert.Equal(290, layout.SidecarBounds.Width);
    }

    [Fact]
    public void Compute_TitleBarHeightBeyondConnector_ClampsTabInsideConnector()
    {
        var connector = new Rectangle(100, 200, 500, 100);
        var workArea = new Rectangle(0, 0, 1400, 900);

        var layout = FleetTrackerDockGeometry.Compute(
            connector,
            workArea,
            360,
            sidecarOpen: false,
            titleBarHeight: 1000);

        Assert.Equal(60, layout.TabBounds.Height);
        Assert.Equal(connector.Bottom, layout.TabBounds.Bottom);
    }

    [Fact]
    public void Compute_ClosedTabSitsOnConnectorRightEdge()
    {
        var connector = new Rectangle(100, 100, 500, 300);
        var workArea = new Rectangle(0, 0, 1400, 900);

        var layout = FleetTrackerDockGeometry.Compute(connector, workArea, 360, sidecarOpen: false);

        Assert.Equal(FleetTrackerDockSide.Right, layout.Side);
        Assert.Equal(connector.Right - FleetTrackerDockGeometry.TabOverlap, layout.TabBounds.X);
    }
}
