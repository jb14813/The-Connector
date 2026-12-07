using System.Drawing.Drawing2D;

namespace TheConnectorApp.CopyStations;

// Copy panel contract = the generic companion panel plus the "report
// unavailable" state (spec §6.3).
internal interface ICopyStationPanel : ICompanionPanel<CopyStationEntry>
{
    void SetInventoryUnavailable(bool unavailable);
}

// Grouped, owner-drawn list of copy-station devices. Mirrors FleetTrackerForm's
// window style, docking, DPI handling and mouse model exactly; only the paint
// content differs (location headers + six columns).
internal sealed class CopyStationForm : Form, ICopyStationPanel
{
    private ReachabilitySnapshot<CopyStationEntry> _snapshot = ReachabilitySnapshot<CopyStationEntry>.Empty;
    private IReadOnlyList<CopyStationLine> _lines = Array.Empty<CopyStationLine>();
    private CopyStationEntry? _selectedEntry;
    private bool _inventoryUnavailable = true; // until the first good snapshot lands

    public CopyStationForm()
    {
        Text = "Copy";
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

    public event Action<CopyStationEntry>? SelectionRequested;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= NativeMethods.WsExToolWindow;
            return parameters;
        }
    }

    public int GetPreferredWidth(int dpi) => FleetTrackerViewLayout.Scale(CopyStationViewLayout.PreferredLogicalWidth, dpi);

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

    public void SetInventoryUnavailable(bool unavailable)
    {
        if (_inventoryUnavailable == unavailable) return;
        _inventoryUnavailable = unavailable;
        Invalidate();
    }

    public void UpdateSnapshot(ReachabilitySnapshot<CopyStationEntry> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        int previousLineCount = _lines.Count;
        _lines = CopyStationViewLayout.BuildLines(snapshot);
        // Highlight is by reference: an inventory reload replaces the entry
        // objects, so a vanished row clears the highlight (spec §5.2).
        if (_selectedEntry is not null &&
            !_snapshot.Rows.Any(row => ReferenceEquals(row.Entry, _selectedEntry)))
        {
            _selectedEntry = null;
        }

        // Only status changed → leave AutoScrollMinSize alone so the scroll
        // position survives the repaint (spec §5.2 "preserve scroll position").
        if (_lines.Count != previousLineCount)
        {
            AutoScrollMinSize = new Size(0, CopyStationViewLayout.ContentHeight(_lines.Count, DeviceDpi));
        }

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

    // 2026-09-09 (v7.9.5): NO OnActivated → Owner.Activate() here. v7.9.4 tried
    // it and the owner activation on the FIRST click broke the double-click
    // sequence entirely. The Connector is brought forward by the selection
    // handler instead (Form1.ApplyCopySelectionEntry), same effect as Fleet.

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
        int rowHeight = CopyStationViewLayout.RowHeight(dpi);
        int margin = CopyStationViewLayout.Margin(dpi);

        if (_lines.Count == 0)
        {
            // Nonmodal empty state (spec §6.3): missing file or no snapshot yet.
            string message = _inventoryUnavailable
                ? "Copy station report unavailable"
                : "No copy stations listed";
            TextRenderer.DrawText(
                e.Graphics,
                message,
                Font,
                new Rectangle(margin, margin, Math.Max(0, ClientSize.Width - margin * 2), rowHeight * 2),
                SystemColors.GrayText,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left);
            return;
        }

        int y = margin + AutoScrollPosition.Y;
        var columns = CopyStationViewLayout.GetColumns(ClientSize.Width, dpi);
        using var separatorPen = new Pen(SystemColors.ControlLight, 1f);
        using var headerFont = new Font(Font, FontStyle.Bold);

        foreach (var line in _lines)
        {
            if (y + rowHeight >= 0 && y <= ClientSize.Height)
            {
                var lineBounds = new Rectangle(0, y, ClientSize.Width, rowHeight);
                if (line.Kind == CopyStationLineKind.Header)
                {
                    e.Graphics.FillRectangle(SystemBrushes.ControlLight, lineBounds);
                    DrawCell(e.Graphics, line.Header, new Rectangle(FleetTrackerViewLayout.Scale(4, dpi), y, ClientSize.Width, rowHeight), SystemColors.WindowText, dpi, headerFont);
                }
                else
                {
                    var row = line.Row!;
                    bool selected = ReferenceEquals(row.Entry, _selectedEntry);
                    if (selected)
                    {
                        e.Graphics.FillRectangle(SystemBrushes.Highlight, lineBounds);
                    }

                    e.Graphics.DrawLine(separatorPen, lineBounds.Left, lineBounds.Bottom - 1, lineBounds.Right, lineBounds.Bottom - 1);

                    int dotLeft = FleetTrackerViewLayout.Scale(10, dpi);
                    int dotTop = y + FleetTrackerViewLayout.Scale(7, dpi);
                    int dotSize = FleetTrackerViewLayout.Scale(10, dpi);
                    using (var dotBrush = new SolidBrush(CopyStationViewLayout.StatusColor(row.Status)))
                    using (var dotPen = new Pen(SystemColors.ControlDarkDark, 1f))
                    {
                        e.Graphics.FillEllipse(dotBrush, dotLeft, dotTop, dotSize, dotSize);
                        e.Graphics.DrawEllipse(dotPen, dotLeft, dotTop, dotSize, dotSize);
                    }

                    // 2026-09-09 (v7.9.5): dot + name + IP + ping, like Fleet's
                    // dot + tail + serial + IP + ping. No status text, no device
                    // type column (smoke feedback: keep the panel Fleet-sized).
                    Color textColor = selected ? SystemColors.HighlightText : SystemColors.WindowText;
                    DrawCell(e.Graphics, row.Entry.DeviceName, Offset(columns.DeviceName, y), textColor, dpi, Font);
                    DrawCell(e.Graphics, row.Entry.Ip, Offset(columns.Ip, y), textColor, dpi, Font);
                    // Latency only for Online rows (spec §5.2).
                    string ping = row.Status == FleetReachabilityStatus.Online && row.LatencyMs is { } ms ? ms.ToString() : "-";
                    DrawCell(e.Graphics, ping, Offset(columns.Ping, y), textColor, dpi, Font);
                }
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

        var row = HitTestDevice(e.Y);
        if (row is null)
        {
            return;
        }

        _selectedEntry = row.Entry;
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

        var row = HitTestDevice(e.Y);
        if (row is null)
        {
            return; // header lines are not selectable
        }

        _selectedEntry = row.Entry;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Invalidate();
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        AutoScrollMinSize = new Size(0, CopyStationViewLayout.ContentHeight(_lines.Count, DeviceDpi));
    }

    private ReachabilityRow<CopyStationEntry>? HitTestDevice(int clientY)
    {
        int lineIndex = CopyStationViewLayout.HitTestLine(clientY, -AutoScrollPosition.Y, _lines.Count, DeviceDpi);
        if (lineIndex < 0)
        {
            return null;
        }

        var line = _lines[lineIndex];
        return line.Kind == CopyStationLineKind.Device ? line.Row : null;
    }

    private static void DrawCell(Graphics graphics, string text, Rectangle bounds, Color color, int dpi, Font font)
    {
        bounds.X += FleetTrackerViewLayout.Scale(6, dpi);
        bounds.Width = Math.Max(0, bounds.Width - FleetTrackerViewLayout.Scale(6, dpi));
        TextRenderer.DrawText(
            graphics,
            text,
            font,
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
}
