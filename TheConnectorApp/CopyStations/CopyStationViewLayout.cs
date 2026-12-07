namespace TheConnectorApp.CopyStations;

internal enum CopyStationLineKind
{
    Header,
    Device
}

// One painted line of the Copy panel: either a location header or a device row.
internal readonly record struct CopyStationLine(
    CopyStationLineKind Kind,
    string Header,
    ReachabilityRow<CopyStationEntry>? Row);

internal readonly record struct CopyStationColumns(
    Rectangle DeviceName,
    Rectangle Ip,
    Rectangle Ping);

// Pure layout math for CopyStationForm, kept UI-free so grouping and hit
// testing are unit-testable. Row height, margin and DPI scaling reuse Fleet's
// values so the two panels look like one family.
internal static class CopyStationViewLayout
{
    // 2026-09-09 (v7.9.5): same width as Fleet's panel. The row is now
    // dot + device name + IP + ping, which fits Fleet's 300 logical px.
    public const int PreferredLogicalWidth = 300;

    public static int Margin(int dpi) => FleetTrackerViewLayout.Margin(dpi);

    public static int RowHeight(int dpi) => FleetTrackerViewLayout.RowHeight(dpi);

    // Flattens the (already location-sorted) snapshot into header + device
    // lines. A header is emitted every time the location code changes, so a
    // group stays visible even when all of its devices are offline (spec §5.2).
    public static IReadOnlyList<CopyStationLine> BuildLines(ReachabilitySnapshot<CopyStationEntry> snapshot)
    {
        var lines = new List<CopyStationLine>();
        string? currentCode = null;
        foreach (var row in snapshot.Rows)
        {
            if (!string.Equals(currentCode, row.Entry.LocationCode, StringComparison.OrdinalIgnoreCase))
            {
                currentCode = row.Entry.LocationCode;
                lines.Add(new CopyStationLine(CopyStationLineKind.Header, row.Entry.GroupHeader, null));
            }

            lines.Add(new CopyStationLine(CopyStationLineKind.Device, string.Empty, row));
        }

        return lines;
    }

    public static int ContentHeight(int lineCount, int dpi) => FleetTrackerViewLayout.ContentHeight(lineCount, dpi);

    public static int HitTestLine(int clientY, int scrollY, int lineCount, int dpi) =>
        FleetTrackerViewLayout.HitTestRow(clientY, scrollY, lineCount, dpi);

    // Same geometry rules as FleetTrackerViewLayout.GetColumns: fixed name and
    // IP columns after the dot, ping takes the remainder, IP shrinks (never
    // below its floor) when the panel is narrower than the fixed columns.
    public static CopyStationColumns GetColumns(int clientWidth, int dpi)
    {
        int rowHeight = RowHeight(dpi);
        int x = FleetTrackerViewLayout.Scale(24, dpi);            // after the status dot
        int nameWidth = FleetTrackerViewLayout.Scale(130, dpi);   // "hw-copy-station-NN" untruncated at 9pt
        int ipWidth = FleetTrackerViewLayout.Scale(96, dpi);      // Fleet's IP width
        int pingMinimumWidth = FleetTrackerViewLayout.Scale(42, dpi);

        var name = new Rectangle(x, 0, nameWidth, rowHeight);
        x += nameWidth;
        var ip = new Rectangle(x, 0, ipWidth, rowHeight);
        x += ipWidth;

        if (clientWidth - x < pingMinimumWidth)
        {
            int shortage = pingMinimumWidth - (clientWidth - x);
            int minimumIpWidth = FleetTrackerViewLayout.Scale(48, dpi);
            int newIpRight = Math.Max(ip.Left + minimumIpWidth, ip.Right - shortage);
            ip = Rectangle.FromLTRB(ip.Left, 0, newIpRight, rowHeight);
            x = ip.Right;
        }

        var ping = Rectangle.FromLTRB(x, 0, Math.Max(x, clientWidth), rowHeight);
        return new CopyStationColumns(name, ip, ping);
    }

    public static string StatusText(FleetReachabilityStatus status) => status switch
    {
        FleetReachabilityStatus.Checking => "Checking",
        FleetReachabilityStatus.Online => "Online",
        FleetReachabilityStatus.Offline => "Offline",
        FleetReachabilityStatus.InvalidIp => "Bad IP",
        _ => "Unknown"
    };

    // Same palette as FleetTrackerForm.StatusColor (kept private there on purpose).
    public static Color StatusColor(FleetReachabilityStatus status) => status switch
    {
        FleetReachabilityStatus.Checking => Color.FromArgb(218, 165, 32),
        FleetReachabilityStatus.Online => Color.FromArgb(0, 128, 0),
        FleetReachabilityStatus.Offline => Color.FromArgb(255, 0, 0),
        FleetReachabilityStatus.InvalidIp => Color.FromArgb(105, 105, 105),
        _ => Color.FromArgb(112, 128, 144)
    };
}
