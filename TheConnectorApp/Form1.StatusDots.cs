using System.Drawing.Drawing2D;

namespace TheConnectorApp;

// 2026-09-10 (v7.11.7): the Quickbase and Asset Panda status dots next to
// Settings, drawn the way the Fleet Tracker draws its dots: an anti-aliased
// filled circle with a thin ControlDarkDark ring. They used to be square
// panels clipped with an elliptical Region, which cuts on whole pixels and
// leaves a jagged edge. The panels stay (Form1.Designer.cs is untouched); each
// shows its parent's background behind the circle, and its state colour lives
// in _statusDotColors instead of in BackColor.
public partial class Form1
{
    private readonly Dictionary<Panel, Color> _statusDotColors = new();
    private bool _statusDotsOwnerDrawn;

    // Called from LayoutStatusDots and MakeStatusDotsCircular.
    private void ApplyStatusDotShape()
    {
        Panel[] dots = [quickbaseStatusDot, assetStatusDot];
        if (!_statusDotsOwnerDrawn)
        {
            _statusDotsOwnerDrawn = true;
            foreach (var dot in dots)
            {
                // Keep the Designer's grey as the first state unless one is already set.
                _statusDotColors.TryAdd(dot, dot.BackColor);
                dot.BackColor = dot.Parent?.BackColor ?? SystemColors.Control;
                dot.Paint += (_, e) => DrawStatusDot(e.Graphics, dot.ClientRectangle, StatusDotColor(dot), dot.BackColor);
            }
        }

        foreach (var dot in dots)
        {
            // Drop any old clip so the whole square paints, then redraw the circle.
            var oldRegion = dot.Region;
            if (oldRegion is not null)
            {
                dot.Region = null;
                oldRegion.Dispose();
            }

            dot.Invalidate();
        }
    }

    private void SetStatusDotColor(Panel dot, Color color)
    {
        if (_statusDotColors.TryGetValue(dot, out var current) && current == color) return;
        _statusDotColors[dot] = color;
        dot.Invalidate();
    }

    private Color StatusDotColor(Panel dot) =>
        _statusDotColors.TryGetValue(dot, out var color) ? color : Color.DarkGray;

    // The Fleet Tracker's dot: an anti-aliased fill and a 1 px ControlDarkDark
    // ring, inset one pixel so the ring stays inside the square.
    internal static void DrawStatusDot(Graphics g, Rectangle bounds, Color fill, Color background)
    {
        var state = g.Save();
        try
        {
            using (var back = new SolidBrush(background))
            {
                g.FillRectangle(back, bounds);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            float size = Math.Min(bounds.Width, bounds.Height) - 1f;
            float left = bounds.Left + (bounds.Width - 1f - size) / 2f;
            float top = bounds.Top + (bounds.Height - 1f - size) / 2f;
            using var brush = new SolidBrush(fill);
            using var pen = new Pen(SystemColors.ControlDarkDark, 1f);
            g.FillEllipse(brush, left, top, size, size);
            g.DrawEllipse(pen, left, top, size, size);
        }
        finally
        {
            g.Restore(state);
        }
    }
}
