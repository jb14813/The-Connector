using System.Drawing.Drawing2D;

namespace TheConnectorApp;

internal sealed class FleetTrackerForm : Form, IFleetTrackerPanel
{
    private const int PreferredLogicalWidth = 300;
    private FleetMonitorSnapshot _snapshot = FleetMonitorSnapshot.Empty;
    private TailEntry? _selectedEntry;
    private readonly ToolTip _rowToolTip = new();
    private TailEntry? _tooltipEntry;

    public FleetTrackerForm()
    {
        Text = "Fleet Tracker";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScroll = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = SystemColors.Control;
        Font = SystemFonts.MessageBoxFont;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
    }

    public event Action<TailEntry>? SelectionRequested;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= NativeMethods.WsExToolWindow;
            return parameters;
        }
    }

    public int GetPreferredWidth(int dpi) => FleetTrackerViewLayout.Scale(PreferredLogicalWidth, dpi);

    public int GetMinimumWidth(int dpi) =>
        FleetTrackerViewLayout.Scale(FleetTrackerDockGeometry.MinimumSidecarWidth, dpi);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        int preference = NativeMethods.DwmWindowCornerPreferenceRound;
        _ = NativeMethods.DwmSetWindowAttribute(
            Handle,
            NativeMethods.DwmaWindowCornerPreference,
            ref preference,
            sizeof(int));
    }

    public void UpdateSnapshot(FleetMonitorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        if (_tooltipEntry is not null && !_snapshot.Rows.Any(row => ReferenceEquals(row.Entry, _tooltipEntry)))
        {
            _tooltipEntry = null;
            _rowToolTip.SetToolTip(this, string.Empty);
        }
        if (_selectedEntry is not null &&
            !_snapshot.Rows.Any(row => ReferenceEquals(row.Entry, _selectedEntry)))
        {
            _selectedEntry = null;
        }

        AutoScrollMinSize = new Size(
            0,
            FleetTrackerViewLayout.ContentHeight(_snapshot.Rows.Count, DeviceDpi));
        Invalidate();
    }

    public void ShowOwned(Form owner)
    {
        if (!Visible)
        {
            Show(owner);
        }
    }

    public void SetDockBounds(Rectangle bounds, bool raiseToTop)
    {
        if (!IsHandleCreated)
        {
            Bounds = bounds;
            return;
        }

        uint flags = NativeMethods.SwpNoActivate;
        if (raiseToTop)
        {
            flags |= NativeMethods.SwpShowWindow;
        }
        else
        {
            flags |= NativeMethods.SwpNoZOrder;
        }

        _ = NativeMethods.SetWindowPos(
            Handle,
            IntPtr.Zero,
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            flags);
    }

    public void HidePanel() => Hide();

    public void ClearSelectionHighlight()
    {
        if (_selectedEntry is null)
        {
            return;
        }

        _selectedEntry = null;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(SystemColors.Control);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

        int dpi = DeviceDpi;
        int rowHeight = FleetTrackerViewLayout.RowHeight(dpi);
        int margin = FleetTrackerViewLayout.Margin(dpi);
        int y = margin + AutoScrollPosition.Y;
        var columns = FleetTrackerViewLayout.GetColumns(ClientSize.Width, dpi);
        using var separatorPen = new Pen(SystemColors.ControlLight, 1f);

        foreach (var row in _snapshot.Rows)
        {
            if (y + rowHeight >= 0 && y <= ClientSize.Height)
            {
                var rowBounds = new Rectangle(0, y, ClientSize.Width, rowHeight);
                bool selected = ReferenceEquals(row.Entry, _selectedEntry);
                if (selected)
                {
                    e.Graphics.FillRectangle(SystemBrushes.Highlight, rowBounds);
                }

                e.Graphics.DrawLine(
                    separatorPen,
                    rowBounds.Left,
                    rowBounds.Bottom - 1,
                    rowBounds.Right,
                    rowBounds.Bottom - 1);

                int dotLeft = FleetTrackerViewLayout.Scale(10, dpi);
                int dotTop = y + FleetTrackerViewLayout.Scale(7, dpi);
                int dotSize = FleetTrackerViewLayout.Scale(10, dpi);
                using (var dotBrush = new SolidBrush(StatusColor(row.Status)))
                using (var dotPen = new Pen(SystemColors.ControlDarkDark, 1f))
                {
                    e.Graphics.FillEllipse(dotBrush, dotLeft, dotTop, dotSize, dotSize);
                    e.Graphics.DrawEllipse(dotPen, dotLeft, dotTop, dotSize, dotSize);
                }

                Color textColor = selected ? SystemColors.HighlightText : SystemColors.WindowText;
                DrawCell(e.Graphics, VisibleTail(row.Entry), Offset(columns.Tail, y), textColor, dpi);
                DrawCell(e.Graphics, VisibleSerial(row.Entry), Offset(columns.Serial, y), textColor, dpi);
                DrawCell(e.Graphics, string.IsNullOrWhiteSpace(row.Entry.Ip) ? "-" : row.Entry.Ip,
                    Offset(columns.Ip, y), textColor, dpi);
                DrawCell(e.Graphics, row.LatencyMs?.ToString() ?? "-", Offset(columns.Ping, y), textColor, dpi);
            }

            y += rowHeight;
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        int rowIndex = FleetTrackerViewLayout.HitTestRow(
            e.Y,
            -AutoScrollPosition.Y,
            _snapshot.Rows.Count,
            DeviceDpi);
        if (rowIndex < 0)
        {
            return;
        }

        _selectedEntry = _snapshot.Rows[rowIndex].Entry;
        Invalidate();
        SelectionRequested?.Invoke(_selectedEntry);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        int rowIndex = FleetTrackerViewLayout.HitTestRow(
            e.Y,
            -AutoScrollPosition.Y,
            _snapshot.Rows.Count,
            DeviceDpi);
        if (rowIndex < 0)
        {
            return;
        }

        _selectedEntry = _snapshot.Rows[rowIndex].Entry;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int index = FleetTrackerViewLayout.HitTestRow(
            e.Y, -AutoScrollPosition.Y, _snapshot.Rows.Count, DeviceDpi);
        var entry = index >= 0 ? _snapshot.Rows[index].Entry : null;
        if (ReferenceEquals(entry, _tooltipEntry)) return;
        _tooltipEntry = entry;
        _rowToolTip.SetToolTip(this, entry?.Display ?? string.Empty);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _tooltipEntry = null;
        _rowToolTip.SetToolTip(this, string.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _rowToolTip.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Invalidate();
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        _tooltipEntry = null;
        _rowToolTip.SetToolTip(this, string.Empty);
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        AutoScrollMinSize = new Size(
            0,
            FleetTrackerViewLayout.ContentHeight(_snapshot.Rows.Count, DeviceDpi));
    }

    private void DrawCell(Graphics graphics, string text, Rectangle bounds, Color color, int dpi)
    {
        bounds.X += FleetTrackerViewLayout.Scale(6, dpi);
        bounds.Width = Math.Max(0, bounds.Width - FleetTrackerViewLayout.Scale(6, dpi));
        TextRenderer.DrawText(
            graphics,
            text,
            Font,
            bounds,
            color,
            TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix |
            TextFormatFlags.NoPadding);
    }

    private static Rectangle Offset(Rectangle source, int y) =>
        new(source.X, y, source.Width, source.Height);

    private static string VisibleTail(TailEntry entry) => entry.VisibleTail;

    private static string VisibleSerial(TailEntry entry) =>
        string.IsNullOrWhiteSpace(entry.Serial) ||
        string.Equals(entry.Serial, "N/A", StringComparison.OrdinalIgnoreCase)
            ? entry.DestinationTail
            : entry.Serial;

    private static Color StatusColor(FleetReachabilityStatus status) => status switch
    {
        FleetReachabilityStatus.Checking => Color.FromArgb(218, 165, 32),
        FleetReachabilityStatus.Online => Color.FromArgb(0, 128, 0),
        FleetReachabilityStatus.Offline => Color.FromArgb(255, 0, 0),
        FleetReachabilityStatus.InvalidIp => Color.FromArgb(105, 105, 105),
        _ => Color.FromArgb(112, 128, 144)
    };
}
