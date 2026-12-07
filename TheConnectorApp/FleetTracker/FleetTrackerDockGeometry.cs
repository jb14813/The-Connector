namespace TheConnectorApp;

internal enum FleetTrackerDockSide
{
    Right,
    Left
}

internal readonly record struct FleetTrackerDockLayout(
    FleetTrackerDockSide Side,
    Rectangle SidecarBounds,
    Rectangle TabBounds);

internal static class FleetTrackerDockGeometry
{
    // 2026-04-29: thin edge-strip handle. 8px wide protrusion attached to the
    // Connector frame; the height is derived from connectorBounds + titleBarHeight
    // so the strip spans from just below the title bar to the bottom of the
    // visible content (no gap). DefaultTabSize.Height is a fallback minimum
    // used when the caller can't supply a meaningful titleBarHeight.
    public static readonly Size DefaultTabSize = new(12, 60);
    public const int MinimumSidecarWidth = 240;
    public const int DefaultSidecarWidth = 360;
    // 2026-04-29: 2px overlap so the tab's left edge eats the connector's
    // visible right-frame line. With width=12 and overlap=2, the tab covers
    // the frame line and protrudes 10 px past the connector edge.
    public const int TabOverlap = 2;

    // Bounds are already physical pixels; only the gap is scaled here.
    public static Rectangle PlaceAdjacentTab(Rectangle first, int slot, int dpi) =>
        new(first.X, first.Y + Math.Max(0, slot) * (first.Height + FleetTrackerViewLayout.Scale(2, dpi)),
            first.Width, first.Height);

    public static FleetTrackerDockLayout Compute(
        Rectangle connectorBounds,
        Rectangle workArea,
        int sidecarWidth,
        bool sidecarOpen,
        int titleBarHeight = 0,
        int minimumSidecarWidth = MinimumSidecarWidth,
        int tabCount = 1,
        int dpi = 96)
    {
        minimumSidecarWidth = Math.Max(1, minimumSidecarWidth);
        var desiredWidth = Math.Max(minimumSidecarWidth, sidecarWidth <= 0 ? DefaultSidecarWidth : sidecarWidth);
        var tabSize = GetTabSize(connectorBounds, dpi);
        int tabGroupHeight = tabSize.Height * Math.Max(1, tabCount) +
            FleetTrackerViewLayout.Scale(2, dpi) * Math.Max(0, tabCount - 1);
        var side = ChooseSide(connectorBounds, workArea, desiredWidth, tabSize.Width, sidecarOpen);
        var height = Math.Min(connectorBounds.Height, Math.Max(1, workArea.Height));
        var y = Clamp(connectorBounds.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));
        // Tab is a fixed-height handle pinned to the base of the title bar.
        // titleBarHeight=0 (legacy/test) places it flush at connector.Top.
        var clampedTitleBar = Math.Max(0, Math.Min(titleBarHeight, Math.Max(0, connectorBounds.Height - tabGroupHeight)));
        var tabY = Clamp(
            connectorBounds.Top + clampedTitleBar,
            workArea.Top,
            Math.Max(workArea.Top, workArea.Bottom - tabGroupHeight));

        if (side == FleetTrackerDockSide.Right)
        {
            var tabX = connectorBounds.Right - TabOverlap;
            var sidecarX = sidecarOpen ? tabX + tabSize.Width : tabX;
            var width = sidecarOpen
                ? ClampSidecarWidth(desiredWidth, workArea.Right - sidecarX, minimumSidecarWidth)
                : desiredWidth;

            return new FleetTrackerDockLayout(
                side,
                new Rectangle(sidecarX, y, width, height),
                new Rectangle(tabX, tabY, tabSize.Width, tabSize.Height));
        }
        else
        {
            var tabX = connectorBounds.Left - tabSize.Width + TabOverlap;
            var width = sidecarOpen
                ? ClampSidecarWidth(desiredWidth, tabX - workArea.Left, minimumSidecarWidth)
                : desiredWidth;
            var sidecarX = tabX - width;

            return new FleetTrackerDockLayout(
                side,
                new Rectangle(sidecarX, y, width, height),
                new Rectangle(tabX, tabY, tabSize.Width, tabSize.Height));
        }
    }

    private static Size GetTabSize(Rectangle connectorBounds, int dpi)
    {
        var height = Math.Min(FleetTrackerViewLayout.Scale(DefaultTabSize.Height, dpi), Math.Max(32, connectorBounds.Height));
        return new Size(FleetTrackerViewLayout.Scale(DefaultTabSize.Width, dpi), height);
    }

    private static FleetTrackerDockSide ChooseSide(
        Rectangle connectorBounds,
        Rectangle workArea,
        int sidecarWidth,
        int tabWidth,
        bool sidecarOpen)
    {
        var requiredWidth = sidecarOpen ? sidecarWidth + tabWidth : tabWidth;
        var rightFits = connectorBounds.Right + requiredWidth <= workArea.Right;
        var leftFits = connectorBounds.Left - requiredWidth >= workArea.Left;

        if (sidecarOpen && !rightFits && !leftFits)
        {
            var rightAvailable = workArea.Right - (connectorBounds.Right - TabOverlap + tabWidth);
            var leftAvailable = (connectorBounds.Left - tabWidth + TabOverlap) - workArea.Left;
            if (rightAvailable == leftAvailable) return FleetTrackerDockSide.Right;
            return rightAvailable > leftAvailable ? FleetTrackerDockSide.Right : FleetTrackerDockSide.Left;
        }

        if (rightFits || !leftFits) return FleetTrackerDockSide.Right;
        return FleetTrackerDockSide.Left;
    }

    private static int ClampSidecarWidth(int desiredWidth, int availableWidth, int minimumWidth)
    {
        var maxWidth = Math.Max(1, availableWidth);
        if (maxWidth < minimumWidth) return minimumWidth;
        return Clamp(desiredWidth, minimumWidth, maxWidth);
    }

    private static int Clamp(int value, int min, int max)
    {
        if (max < min) return min;
        return Math.Min(Math.Max(value, min), max);
    }
}
