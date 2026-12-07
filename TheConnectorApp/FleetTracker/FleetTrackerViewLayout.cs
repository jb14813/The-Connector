namespace TheConnectorApp;

internal readonly record struct FleetTrackerColumns(
    Rectangle Tail,
    Rectangle Serial,
    Rectangle Ip,
    Rectangle Ping);

internal static class FleetTrackerViewLayout
{
    private const int LogicalRowHeight = 24;
    private const int LogicalMargin = 6;

    public static int Scale(int logicalPixels, int dpi)
    {
        int effectiveDpi = dpi <= 0 ? 96 : dpi;
        return Math.Max(1, (int)(((long)logicalPixels * effectiveDpi + 48) / 96));
    }

    public static int RowHeight(int dpi) => Scale(LogicalRowHeight, dpi);

    public static int Margin(int dpi) => Scale(LogicalMargin, dpi);

    public static int ContentHeight(int rowCount, int dpi) =>
        Math.Max(0, rowCount) * RowHeight(dpi) + (Margin(dpi) * 2);

    public static int MaximumScroll(int rowCount, int clientHeight, int dpi) =>
        Math.Max(0, ContentHeight(rowCount, dpi) - Math.Max(0, clientHeight));

    public static int HitTestRow(int clientY, int scrollY, int rowCount, int dpi)
    {
        int contentY = clientY + Math.Max(0, scrollY) - Margin(dpi);
        if (contentY < 0)
        {
            return -1;
        }

        int row = contentY / RowHeight(dpi);
        return row >= 0 && row < rowCount ? row : -1;
    }

    public static FleetTrackerColumns GetColumns(int clientWidth, int dpi)
    {
        int rowHeight = RowHeight(dpi);
        int x = Scale(24, dpi);
        int tailWidth = Scale(78, dpi);
        int serialWidth = Scale(52, dpi);
        int ipWidth = Scale(96, dpi);
        int pingMinimumWidth = Scale(42, dpi);

        var tail = new Rectangle(x, 0, tailWidth, rowHeight);
        x += tailWidth;
        var serial = new Rectangle(x, 0, serialWidth, rowHeight);
        x += serialWidth;
        var ip = new Rectangle(x, 0, ipWidth, rowHeight);
        x += ipWidth;

        if (clientWidth - x < pingMinimumWidth)
        {
            int shortage = pingMinimumWidth - (clientWidth - x);
            int minimumIpWidth = Scale(48, dpi);
            int newIpRight = Math.Max(ip.Left + minimumIpWidth, ip.Right - shortage);
            ip = Rectangle.FromLTRB(ip.Left, 0, newIpRight, rowHeight);
            x = ip.Right;
        }

        var ping = Rectangle.FromLTRB(x, 0, Math.Max(x, clientWidth), rowHeight);
        return new FleetTrackerColumns(tail, serial, ip, ping);
    }
}
