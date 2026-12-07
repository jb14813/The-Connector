namespace TheConnectorApp;

internal class TabStripControl : Control
{
    private const int PreferredTabWidth = 120;
    private const int PlusButtonWidth = 28;
    private const int CloseGlyphSize = 12;
    private const int ScrollButtonWidth = 24;

    private List<TabInfo> _tabs = new();
    private int _hoverCloseIndex = -1;
    private int _firstVisibleTab;
    private bool _plusEnabled = true;
    private int _pressedTab = -1;
    private Point _pressPoint;
    private int _insertionGap = -1;

    public event Action<int>? TabClicked;
    public event Action<int>? TabCloseClicked;
    public event Action? PlusClicked;
    public event Action<int, Point>? TabDragStarted;

    [System.ComponentModel.DefaultValue(false)]
    public bool AllowTabDrag { get; init; }

    // Shell presentation opts in; the main app keeps its existing count-based defaults.
    [System.ComponentModel.DefaultValue(false)]
    public bool AllowCloseLastTab { get; init; }
    [System.ComponentModel.DefaultValue(false)]
    public bool AlwaysShowPlus { get; init; }
    [System.ComponentModel.DefaultValue(false)]
    public bool AllowHorizontalScroll { get; init; }
    [System.ComponentModel.DefaultValue(true)]
    public bool PlusEnabled
    {
        get => _plusEnabled;
        set
        {
            if (_plusEnabled == value) return;
            _plusEnabled = value;
            Invalidate();
        }
    }

    public TabStripControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void SetTabs(List<TabInfo> tabs)
    {
        if (_tabs.Count == tabs.Count && _tabs.Zip(tabs)
            .All(pair => pair.First.Label == pair.Second.Label && pair.First.IsActive == pair.Second.IsActive)) return;
        bool selectionChanged = _tabs.Count != tabs.Count ||
            _tabs.FindIndex(tab => tab.IsActive) != tabs.FindIndex(tab => tab.IsActive);
        _tabs = tabs;
        _pressedTab = -1;
        _hoverCloseIndex = -1;
        if (selectionChanged) EnsureActiveTabVisible();
        Invalidate();
    }

    // internal so CreateBlankTab caps the tab count using the exact same
    // DeviceDpi-scaled computation the strip uses to show/hide the "+" button —
    // avoids a second, divergent cap in Form1 (the 60 is a count heuristic, not
    // the rendered tab width).
    internal int MaxTabs => Math.Max(1, Width / ScaleLogical(60));
    private bool PlusVisible => AlwaysShowPlus || _tabs.Count < MaxTabs;
    private bool CloseVisible => AllowCloseLastTab || _tabs.Count > 1;

    private int ComputeTabWidth()
    {
        if (_tabs.Count == 0) return ScaleLogical(PreferredTabWidth);
        int available = PlusVisible ? (Width - ScaleLogical(PlusButtonWidth)) : Width;
        return Math.Min(ScaleLogical(PreferredTabWidth), Math.Max(1, available / _tabs.Count));
    }

    private StripLayout GetLayout()
    {
        int preferred = ScaleLogical(PreferredTabWidth);
        int plusWidth = PlusVisible ? ScaleLogical(PlusButtonWidth) : 0;
        if (!AllowHorizontalScroll || _tabs.Count * preferred <= Width - plusWidth)
            return new StripLayout(0, _tabs.Count, ComputeTabWidth(), 0, false);

        int left = ScaleLogical(ScrollButtonWidth);
        int available = Math.Max(1, Width - plusWidth - 2 * left);
        int visible = Math.Min(_tabs.Count, Math.Max(1, available / preferred));
        int first = Math.Clamp(_firstVisibleTab, 0, _tabs.Count - visible);
        return new StripLayout(first, visible, Math.Min(preferred, available), left, true);
    }

    private void EnsureActiveTabVisible()
    {
        var layout = GetLayout();
        if (!layout.Overflow) { _firstVisibleTab = 0; return; }
        int active = _tabs.FindIndex(tab => tab.IsActive);
        _firstVisibleTab = layout.First;
        if (active < 0) return;
        if (active < layout.First) _firstVisibleTab = active;
        else if (active >= layout.First + layout.Count) _firstVisibleTab = active - layout.Count + 1;
    }

    private void ScrollTabs(int delta)
    {
        var layout = GetLayout();
        if (!layout.Overflow) return;
        int first = Math.Clamp(layout.First + delta, 0, _tabs.Count - layout.Count);
        if (first == layout.First) return;
        _firstVisibleTab = first;
        _hoverCloseIndex = -1;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var layout = GetLayout();
        int tabWidth = layout.TabWidth;

        g.Clear(SystemColors.Control);

        for (int i = layout.First; i < layout.First + layout.Count; i++)
        {
            var tab = _tabs[i];
            var rect = new Rectangle(layout.Left + (i - layout.First) * tabWidth, 0, tabWidth, Height);

            // Background
            using var bgBrush = new SolidBrush(tab.IsActive ? SystemColors.Window : SystemColors.Control);
            g.FillRectangle(bgBrush, rect);

            // Separator
            if (i > 0)
                g.DrawLine(SystemPens.ControlDark, rect.Left, ScaleLogical(2), rect.Left, Height - ScaleLogical(2));

            // Label (clipped to leave room for close glyph)
            int closeGlyphSize = GetCloseGlyphSize();
            int labelLeftPadding = ScaleLogical(6);
            int labelRight = rect.Right - (CloseVisible ? closeGlyphSize + ScaleLogical(4) : 0);
            var labelRect = new Rectangle(rect.Left + labelLeftPadding, 0, Math.Max(0, labelRight - rect.Left - labelLeftPadding), Height);
            var textColor = tab.IsActive ? SystemColors.ControlText : SystemColors.GrayText;
            TextRenderer.DrawText(g, tab.Label, Font, labelRect, textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // The shell allows closing its final tab; the main app does not.
            if (CloseVisible)
            {
                var closeColor = (_hoverCloseIndex == i) ? Color.DarkRed : SystemColors.GrayText;
                var closeRect = GetCloseRect(i, layout);
                TextRenderer.DrawText(g, "x", Font, closeRect, closeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            // Active accent
            if (tab.IsActive)
            {
                using var accentPen = new Pen(Color.SteelBlue, ScaleLogical(2));
                g.DrawLine(accentPen, rect.Left, Height - 1, rect.Right, Height - 1);
            }
        }

        // Plus button
        if (PlusVisible)
        {
            var plusRect = GetPlusRect(layout);
            TextRenderer.DrawText(g, "+", Font, plusRect, PlusEnabled ? SystemColors.ControlText : SystemColors.GrayText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        if (layout.Overflow)
        {
            DrawScrollButton(g, "‹", new Rectangle(0, 0, layout.Left, Height), layout.First > 0);
            DrawScrollButton(g, "›", GetRightScrollRect(layout), layout.First + layout.Count < _tabs.Count);
        }
        if (_insertionGap >= layout.First && _insertionGap <= layout.First + layout.Count)
        {
            int x = Math.Clamp(layout.Left + (_insertionGap - layout.First) * tabWidth, 1, Math.Max(1, Width - 2));
            using var indicator = new Pen(Color.SteelBlue, ScaleLogical(3));
            g.DrawLine(indicator, x, ScaleLogical(3), x, Height - ScaleLogical(3));
        }
    }

    // Reuse precisely the painted viewport, including its scrolled first index.
    internal int GetInsertionGap(Point point)
    {
        if (!ClientRectangle.Contains(point)) return -1;
        var layout = GetLayout();
        if (layout.Overflow && (point.X < layout.Left || GetRightScrollRect(layout).Contains(point))) return -1;
        if (PlusVisible && GetPlusRect(layout).Contains(point)) return -1;
        int slot = Math.Clamp((point.X - layout.Left + layout.TabWidth / 2) / layout.TabWidth, 0, layout.Count);
        return layout.First + slot;
    }

    internal void ShowInsertionGap(int gap)
    {
        if (_insertionGap == gap) return;
        _insertionGap = gap;
        Invalidate();
    }

    internal void ScrollDuringDrag(Point point)
    {
        var layout = GetLayout();
        if (!layout.Overflow || !ClientRectangle.Contains(point)) return;
        if (point.X < layout.Left) ScrollTabs(-1);
        else if (GetRightScrollRect(layout).Contains(point)) ScrollTabs(1);
    }

    private void DrawScrollButton(Graphics graphics, string glyph, Rectangle rectangle, bool enabled) =>
        TextRenderer.DrawText(graphics, glyph, Font, rectangle, enabled ? SystemColors.ControlText : SystemColors.GrayText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

    private Rectangle GetPlusRect(StripLayout layout) => new(
        layout.Overflow ? Width - ScaleLogical(PlusButtonWidth) : layout.Count * layout.TabWidth,
        0, ScaleLogical(PlusButtonWidth), Height);

    private Rectangle GetRightScrollRect(StripLayout layout) => new(
        Width - (PlusVisible ? ScaleLogical(PlusButtonWidth) : 0) - layout.Left, 0, layout.Left, Height);

    private static int HitTab(Point point, StripLayout layout)
    {
        int slot = (point.X - layout.Left) / layout.TabWidth;
        return point.X >= layout.Left && slot >= 0 && slot < layout.Count ? layout.First + slot : -1;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _pressedTab = -1;
        if (e.Button != MouseButtons.Left || !ClientRectangle.Contains(e.Location)) return;

        var layout = GetLayout();
        if (layout.Overflow)
        {
            if (e.X < layout.Left) { ScrollTabs(-1); return; }
            if (GetRightScrollRect(layout).Contains(e.Location)) { ScrollTabs(1); return; }
        }
        int tabIndex = HitTab(e.Location, layout);

        if (tabIndex >= 0 && tabIndex < _tabs.Count)
        {
            if (CloseVisible && GetCloseRect(tabIndex, layout).Contains(e.Location))
                TabCloseClicked?.Invoke(tabIndex);
            else
            {
                TabClicked?.Invoke(tabIndex);
                if (AllowTabDrag && !IsDisposed)
                {
                    _pressedTab = tabIndex;
                    _pressPoint = e.Location;
                    Capture = true;
                }
            }
        }
        else if (PlusVisible && PlusEnabled)
        {
            if (GetPlusRect(layout).Contains(e.Location))
                PlusClicked?.Invoke();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressedTab >= 0 && AllowTabDrag && e.Button == MouseButtons.Left)
        {
            var threshold = new Rectangle(_pressPoint.X - SystemInformation.DragSize.Width / 2,
                _pressPoint.Y - SystemInformation.DragSize.Height / 2,
                SystemInformation.DragSize.Width, SystemInformation.DragSize.Height);
            if (!threshold.Contains(e.Location))
            {
                int index = _pressedTab;
                _pressedTab = -1;
                Capture = false;
                TabDragStarted?.Invoke(index, PointToScreen(e.Location));
                return;
            }
        }
        var layout = GetLayout();
        int newHover = -1;

        if (CloseVisible && ClientRectangle.Contains(e.Location))
        {
            int tabIndex = HitTab(e.Location, layout);
            if (tabIndex >= 0 && tabIndex < _tabs.Count
                && GetCloseRect(tabIndex, layout).Contains(e.Location))
            {
                newHover = tabIndex;
            }
        }

        if (newHover != _hoverCloseIndex)
        {
            _hoverCloseIndex = newHover;
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (AllowHorizontalScroll && e.Delta != 0)
            ScrollTabs(-Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) / SystemInformation.MouseWheelScrollDelta));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _pressedTab = -1;
        if (AllowTabDrag) Capture = false;
        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) _pressedTab = -1;
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverCloseIndex != -1)
        {
            _hoverCloseIndex = -1;
            Invalidate();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (AllowHorizontalScroll) EnsureActiveTabVisible();
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (AllowHorizontalScroll) EnsureActiveTabVisible();
        Invalidate();
    }

    private Rectangle GetCloseRect(int tabIndex, StripLayout layout)
    {
        int closeGlyphSize = GetCloseGlyphSize();
        int x = layout.Left + (tabIndex - layout.First + 1) * layout.TabWidth - closeGlyphSize - ScaleLogical(4);
        int y = (Height - closeGlyphSize) / 2;
        return new Rectangle(x, y, closeGlyphSize, closeGlyphSize);
    }

    private int GetCloseGlyphSize()
    {
        var textSize = TextRenderer.MeasureText("x", Font);
        return Math.Max(ScaleLogical(CloseGlyphSize), textSize.Height);
    }

    private int ScaleLogical(int value) =>
        (int)Math.Ceiling(value * DeviceDpi / 96f);

    private readonly record struct StripLayout(int First, int Count, int TabWidth, int Left, bool Overflow);
}
