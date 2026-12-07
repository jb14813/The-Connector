using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TheConnectorApp;

internal sealed class FleetTrackerTabForm : Form, IFleetTrackerToggleTab
{
    private const int CornerRadius = 4;
    private readonly ToolTip _toolTip = new();
    private readonly string _label;
    private readonly string? _glyph;
    private bool _open;
    private bool _available = true;
    private bool _hovered;
    private FleetTrackerDockSide _side = FleetTrackerDockSide.Right;
    // 2026-04-30: source of truth for the tab's screen geometry. The dock
    // controller hands us physical-pixel bounds at the connector's current
    // monitor DPI, and we apply them via SetWindowPos directly. WinForms
    // Bounds/Width/Height go through PerMonitorV2 rescaling that drifts the
    // tab on mixed-DPI multi-monitor setups (v6.9.18 broke 150%, v6.9.19's
    // AutoScaleMode=None inverted it and broke 100%). The docked Fleet panel
    // uses SetWindowPos with the same physical-pixel contract.
    private Rectangle _intendedBounds;
    private bool _hasIntendedBounds;

    public FleetTrackerTabForm(string label = "Fleet Tracker", string? glyph = null)
    {
        _label = label;
        _glyph = glyph;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Size = FleetTrackerDockGeometry.DefaultTabSize;
        _toolTip.SetToolTip(this, _label);
        Click += (_, _) => ToggleRequested?.Invoke();
    }

    public event Action? ToggleRequested;

    public void ShowOwned(Form owner)
    {
        if (!Visible)
        {
            Show(owner);
        }
    }

    public void HideTab() => Hide();

    // 2026-04-29: WS_EX_LAYERED — rendering goes through UpdateLayeredWindow
    // with a per-pixel-alpha bitmap. Antialiased rounded corners look right
    // at every angle; no path-vs-region clipping mismatch like Form.Region had.
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WsExLayered;
            return cp;
        }
    }

    public void SetDockState(Rectangle bounds, bool open, bool available, FleetTrackerDockSide side)
    {
        _open = open;
        _available = available;
        _side = side;
        _intendedBounds = bounds;
        _hasIntendedBounds = true;
        _toolTip.SetToolTip(this, available ? _label : $"{_label} not installed");
        ApplyIntendedBounds();
        RenderLayered();
    }

    // 2026-04-30: prefer SetWindowPos over the WinForms Bounds setter so the
    // values land in the OS in raw screen pixels, with no PerMonitorV2 rescale
    // when the form's tracking DPI differs from the connector's monitor DPI.
    // Falls back to setting Size/Location while the handle isn't ready (form
    // not yet shown); OnHandleCreated re-applies via SetWindowPos so the
    // window is created at the intended screen rect.
    private void ApplyIntendedBounds()
    {
        if (!_hasIntendedBounds) return;

        if (IsHandleCreated)
        {
            NativeMethods.SetWindowPos(
                Handle,
                IntPtr.Zero,
                _intendedBounds.X,
                _intendedBounds.Y,
                _intendedBounds.Width,
                _intendedBounds.Height,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
        }
        else
        {
            Location = _intendedBounds.Location;
            Size = _intendedBounds.Size;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Re-apply once the native window exists so the OS takes our intended
        // pixel rect verbatim instead of whatever WinForms cached during
        // form construction at the wrong DPI.
        ApplyIntendedBounds();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ApplyIntendedBounds();
        RenderLayered();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (IsHandleCreated) RenderLayered();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        RenderLayered();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        RenderLayered();
    }

    // OnPaint/OnPaintBackground are no-ops — layered windows render
    // exclusively through UpdateLayeredWindow.
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    private void RenderLayered()
    {
        // Use _intendedBounds, not Width/Height — those reflect WinForms's
        // (possibly rescaled) view of the window, while _intendedBounds is
        // the raw screen rect we just handed to SetWindowPos.
        var w = _hasIntendedBounds ? _intendedBounds.Width : Width;
        var h = _hasIntendedBounds ? _intendedBounds.Height : Height;
        if (!IsHandleCreated || w <= 0 || h <= 0) return;

        using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var fill = !_available
                ? SystemColors.ControlDark
                : _open
                    ? SystemColors.Highlight
                    : _hovered
                        ? SystemColors.ControlDarkDark
                        : SystemColors.ControlDark;

            using var path = BuildOuterRoundedPath();
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            if (!string.IsNullOrEmpty(_glyph))
            {
                // 2026-09-10 (v7.11.6): the word spelled down the strip, one upright letter per row.
                DrawVerticalLabel(
                    g, _glyph, new Rectangle(0, 0, w, h), SystemColors.HighlightText,
                    (SystemFonts.SmallCaptionFont ?? SystemFonts.DefaultFont).FontFamily);
            }
        }

        PushBitmapToWindow(bitmap);
    }

    // Every tab also sizes its letters for this word, the longest tab label,
    // so the Fleet and Copy tabs share one letter size.
    private const string StackSizeReference = "Fleet";

    // Space between stacked letters, as a fraction of the font size.
    private const float LetterGapPerEm = 0.2f;

    // 2026-09-10 (v7.11.6): spells the tab's word ("Fleet", "Copy") down the
    // strip, one upright letter per row, at the largest size whose stack fits.
    // A 12 px strip is too narrow for a word laid out horizontally, so each
    // letter is drawn as a path and placed by its actual ink: centred across
    // the strip, stacked with a fixed gap, the whole column centred along it.
    internal static void DrawVerticalLabel(Graphics g, string label, Rectangle bounds, Color color, FontFamily family)
    {
        if (string.IsNullOrEmpty(label)) return;
        // Keep clear of the strip's sides and of its rounded ends.
        int sidePadding = Math.Max(1, bounds.Width / 12);
        int endPadding = Math.Max(4, bounds.Height / 10);
        int bandWidth = bounds.Width - 2 * sidePadding;
        int bandLength = bounds.Height - 2 * endPadding;
        if (bandWidth <= 0 || bandLength <= 0) return;

        float maxEm = bandWidth * 2f;
        float em = Math.Min(
            FitStackedLabelEm(px => LetterInks(label, family, px), bandWidth, bandLength, LetterGapPerEm, maxEm),
            FitStackedLabelEm(px => LetterInks(StackSizeReference, family, px), bandWidth, bandLength, LetterGapPerEm, maxEm));

        var letters = new List<GraphicsPath>(label.Length);
        try
        {
            foreach (char letter in label)
            {
                letters.Add(LetterPath(letter, family, em));
            }

            var inks = letters.ConvertAll(path => path.GetBounds());
            var slots = LayoutStackedLetters(inks.ConvertAll(ink => ink.Size), bounds, LetterGap(em, LetterGapPerEm));

            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var brush = new SolidBrush(color);
                for (int i = 0; i < letters.Count; i++)
                {
                    // Move each letter's ink onto its slot.
                    using var move = new Matrix();
                    move.Translate(slots[i].Left - inks[i].Left, slots[i].Top - inks[i].Top);
                    letters[i].Transform(move);
                    g.FillPath(brush, letters[i]);
                }
            }
            finally
            {
                g.Restore(state);
            }
        }
        finally
        {
            foreach (var path in letters) path.Dispose();
        }
    }

    // The largest em size, in 0.5 px steps, whose stack fits the band: its
    // widest letter across the strip, and its letters plus gaps along it.
    // Falls back to the minimum when nothing fits.
    internal static float FitStackedLabelEm(
        Func<float, IReadOnlyList<SizeF>> letterInks,
        int bandWidth,
        int bandLength,
        float gapPerEm = LetterGapPerEm,
        float maxEm = 16f,
        float minEm = 6f)
    {
        for (float em = maxEm; em > minEm; em -= 0.5f)
        {
            var inks = letterInks(em);
            float widest = 0f, length = 0f;
            foreach (var ink in inks)
            {
                widest = Math.Max(widest, ink.Width);
                length += ink.Height;
            }

            length += LetterGap(em, gapPerEm) * Math.Max(0, inks.Count - 1);
            if (widest <= bandWidth && length <= bandLength)
            {
                return em;
            }
        }

        return minEm;
    }

    // One upright letter per row: each centred across the strip, stacked top
    // to bottom with a fixed gap, the whole stack centred along the strip.
    internal static IReadOnlyList<RectangleF> LayoutStackedLetters(IReadOnlyList<SizeF> inks, Rectangle bounds, float gap)
    {
        float total = gap * Math.Max(0, inks.Count - 1);
        foreach (var ink in inks) total += ink.Height;

        float y = bounds.Top + (bounds.Height - total) / 2f;
        var slots = new List<RectangleF>(inks.Count);
        foreach (var ink in inks)
        {
            slots.Add(new RectangleF(bounds.Left + (bounds.Width - ink.Width) / 2f, y, ink.Width, ink.Height));
            y += ink.Height + gap;
        }

        return slots;
    }

    // At least a pixel between letters, so they never touch.
    private static float LetterGap(float em, float gapPerEm) => Math.Max(1f, em * gapPerEm);

    private static IReadOnlyList<SizeF> LetterInks(string text, FontFamily family, float em)
    {
        var sizes = new List<SizeF>(text.Length);
        foreach (char letter in text)
        {
            using var path = LetterPath(letter, family, em);
            sizes.Add(path.GetBounds().Size);
        }

        return sizes;
    }

    private static GraphicsPath LetterPath(char letter, FontFamily family, float em)
    {
        var path = new GraphicsPath();
        path.AddString(letter.ToString(), family, (int)FontStyle.Bold, em, PointF.Empty, StringFormat.GenericTypographic);
        return path;
    }

    private void PushBitmapToWindow(Bitmap bmp)
    {
        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        var memDc = NativeMethods.CreateCompatibleDC(screenDc);
        var hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        var oldBmp = NativeMethods.SelectObject(memDc, hBmp);

        try
        {
            // _intendedBounds is the screen rect we authoritatively own — must
            // match the bitmap dimensions used above for UpdateLayeredWindow.
            var topLoc = _hasIntendedBounds
                ? _intendedBounds.Location
                : new Point(Left, Top);
            var size = new Size(bmp.Width, bmp.Height);
            var srcLoc = new Point(0, 0);
            var blend = new NativeMethods.BlendFunction
            {
                BlendOp = NativeMethods.AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AcSrcAlpha
            };
            NativeMethods.UpdateLayeredWindow(
                Handle, screenDc,
                ref topLoc, ref size,
                memDc, ref srcLoc,
                0, ref blend,
                NativeMethods.UlwAlpha);
        }
        finally
        {
            NativeMethods.SelectObject(memDc, oldBmp);
            NativeMethods.DeleteObject(hBmp);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private GraphicsPath BuildOuterRoundedPath()
    {
        // Round only the corners on the side facing the sidecar. The other
        // side is square so the strip sits flush against (and now overlaps)
        // the Connector frame.
        var path = new GraphicsPath();
        var w = _hasIntendedBounds ? _intendedBounds.Width : Width;
        var h = _hasIntendedBounds ? _intendedBounds.Height : Height;
        var rect = new Rectangle(0, 0, w, h);
        var d = CornerRadius * 2;

        if (_side == FleetTrackerDockSide.Right)
        {
            path.AddLine(rect.Left, rect.Top, rect.Right - CornerRadius, rect.Top);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddLine(rect.Right, rect.Top + CornerRadius, rect.Right, rect.Bottom - CornerRadius);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddLine(rect.Right - CornerRadius, rect.Bottom, rect.Left, rect.Bottom);
            path.AddLine(rect.Left, rect.Bottom, rect.Left, rect.Top);
        }
        else
        {
            path.AddLine(rect.Right, rect.Top, rect.Left + CornerRadius, rect.Top);
            path.AddArc(rect.Left, rect.Top, d, d, 270, -90);
            path.AddLine(rect.Left, rect.Top + CornerRadius, rect.Left, rect.Bottom - CornerRadius);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 180, -90);
            path.AddLine(rect.Left + CornerRadius, rect.Bottom, rect.Right, rect.Bottom);
            path.AddLine(rect.Right, rect.Bottom, rect.Right, rect.Top);
        }

        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }
}
