using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Xunit;

namespace TheConnectorApp.Tests.Integration;

/// <summary>
/// Integration tests for TabStripControl. Requires a WinForms STA thread
/// because the control uses GDI+ rendering and WinForms event handling.
/// Uses reflection to invoke OnMouseDown since TabStripControl is sealed.
/// </summary>
public class TabStripControlTests
{
    // Missing opt-in or threshold gating either enables main-tab drags or moves on clicks.
    [WinFormsTheory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void LabelDragRequiresOptInAndWindowsThreshold(bool enabled, int expected)
    {
        using var ctl = CreateControl(allowTabDrag: enabled);
        ctl.SetTabs(MakeTabs(("A", true), ("B", false)));
        int started = 0;
        Point screen = default;
        Action<int, Point> handler = (index, point) => { Assert.Equal(0, index); started++; screen = point; };
        ctl.TabDragStarted += handler;
        SimulateMouseDown(ctl, 20, 15);
        Assert.Equal(0, started);
        Mouse(ctl, "OnMouseMove", 20, 15);
        Assert.Equal(0, started);
        Mouse(ctl, "OnMouseMove", 20 + SystemInformation.DragSize.Width, 15);
        Mouse(ctl, "OnMouseMove", 30 + SystemInformation.DragSize.Width, 15);
        Assert.Equal(expected, started);
        if (enabled) Assert.Equal(ctl.PointToScreen(new Point(20 + SystemInformation.DragSize.Width, 15)), screen);
    }

    [WinFormsFact]
    public void DragNeverStartsFromClosePlusArrowsOrReleasedPress()
    {
        using var ctl = new TabStripControl { AllowTabDrag = true, AllowCloseLastTab = true, AlwaysShowPlus = true, AllowHorizontalScroll = true, Size = new Size(480, 28) };
        ctl.CreateControl();
        ctl.SetTabs(MakeTabs(("A", true), ("B", false), ("C", false), ("D", false)));
        int started = 0;
        ctl.TabDragStarted += (_, _) => started++;
        int scale = ctl.DeviceDpi;
        ctl.Width = 480 * scale / 96;
        foreach (int x in new[] { 134, 466, 12, 440 })
        {
            SimulateMouseDown(ctl, x * scale / 96, ctl.Height / 2);
            Mouse(ctl, "OnMouseMove", 60 * scale / 96, 80);
        }
        SimulateMouseDown(ctl, 60 * scale / 96, ctl.Height / 2);
        Mouse(ctl, "OnMouseUp", 60 * scale / 96, ctl.Height / 2);
        Mouse(ctl, "OnMouseMove", 60 * scale / 96, 80);
        Assert.Equal(0, started);
    }

    [WinFormsFact]
    public void OverflowInsertionUsesPaintedViewportAndClearsIndicator()
    {
        using var ctl = new TabStripControl { AllowHorizontalScroll = true, AlwaysShowPlus = true, Height = 28 };
        ctl.CreateControl();
        int dpi = ctl.DeviceDpi;
        ctl.Width = 480 * dpi / 96;
        ctl.SetTabs(MakeTabs(("A", true), ("B", false), ("C", false), ("D", false), ("E", false)));
        Assert.Equal(0, ctl.GetInsertionGap(new Point(30 * dpi / 96, 12)));
        Assert.Equal(1, ctl.GetInsertionGap(new Point(100 * dpi / 96, 12)));
        Assert.Equal(3, ctl.GetInsertionGap(new Point(390 * dpi / 96, 12)));
        Assert.Equal(-1, ctl.GetInsertionGap(new Point(12 * dpi / 96, 12)));
        Assert.Equal(-1, ctl.GetInsertionGap(new Point(440 * dpi / 96, 12)));
        Assert.Equal(-1, ctl.GetInsertionGap(new Point(466 * dpi / 96, 12)));
        ctl.ScrollDuringDrag(new Point(440 * dpi / 96, 12));
        Assert.Equal(1, ctl.GetInsertionGap(new Point(30 * dpi / 96, 12)));
        Assert.Equal(4, ctl.GetInsertionGap(new Point(390 * dpi / 96, 12)));
        ctl.ShowInsertionGap(2);
        using (var shown = RenderToBitmap(ctl))
            Assert.Equal(Color.SteelBlue.ToArgb(), shown.GetPixel(144 * dpi / 96, 4 * dpi / 96).ToArgb());
        ctl.ShowInsertionGap(-1);
        using var cleared = RenderToBitmap(ctl);
        Assert.NotEqual(Color.SteelBlue.ToArgb(), cleared.GetPixel(144 * dpi / 96, 4 * dpi / 96).ToArgb());
    }

    private static void Mouse(Control control, string method, int x, int y) =>
        typeof(Control).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(control, [new MouseEventArgs(MouseButtons.Left, 1, x, y, 0)]);

    // Wrong DPI scaling/overflow origin closes a neighbour or activates instead of closing.
    [WinFormsFact]
    public void ShellOverflowKeepsWholeCloseTargetsAndScrollsAtCurrentDpi()
    {
        using var ctl = new TabStripControl
        {
            AllowCloseLastTab = true, AlwaysShowPlus = true, AllowHorizontalScroll = true
        };
        ctl.CreateControl();
        int dpi = ctl.DeviceDpi;
        ctl.Size = new Size(480 * dpi / 96, 28 * dpi / 96);
        var tabs = new List<TabInfo>();
        for (int i = 0; i < 20; i++) tabs.Add(new TabInfo { Label = $"Shell {i + 1} — ended", IsActive = i == 0 });
        ctl.SetTabs(tabs);
        var closed = new List<int>();
        var selected = new List<int>();
        int plus = 0;
        ctl.TabCloseClicked += closed.Add;
        ctl.TabClicked += selected.Add;
        ctl.PlusClicked += () => plus++;
        // Three complete 120-logical-pixel tabs follow the left arrow.
        foreach (int x in new[] { 134, 254, 374 }) SimulateMouseDown(ctl, x * dpi / 96, ctl.Height / 2);
        Assert.Equal(new[] { 0, 1, 2 }, closed);
        Assert.Empty(selected);
        SimulateMouseDown(ctl, 440 * dpi / 96, ctl.Height / 2); // scroll one tab right
        SimulateMouseDown(ctl, 134 * dpi / 96, ctl.Height / 2);
        Assert.Equal(1, closed[3]);
        // A label-only status refresh must not reset a user's scroll position.
        var refreshed = new List<TabInfo>(tabs);
        refreshed[0] = new TabInfo { Label = "Shell 1 — ended (updated)", IsActive = true };
        ctl.SetTabs(refreshed);
        SimulateMouseDown(ctl, 134 * dpi / 96, ctl.Height / 2);
        Assert.Equal(1, closed[4]);
        SimulateMouseDown(ctl, 466 * dpi / 96, ctl.Height / 2);
        Assert.Equal(1, plus);
        ctl.PlusEnabled = false;
        SimulateMouseDown(ctl, 466 * dpi / 96, ctl.Height / 2);
        Assert.Equal(1, plus);
        SimulateMouseDown(ctl, 12 * dpi / 96, ctl.Height / 2);
        SimulateMouseDown(ctl, 134 * dpi / 96, ctl.Height / 2);
        Assert.Equal(0, closed[5]);
        using var bitmap = RenderToBitmap(ctl);
        SaveVisual(bitmap, $"shell-strip-{dpi}dpi.png");
    }

    // Shell opt-ins must not leak into the main app's DPI-derived cap or final-tab rule.
    [WinFormsFact]
    public void MainDefaultsRetainDpiCapAndSuppressFinalClose()
    {
        using var ctl = CreateControl();
        int dpi = ctl.DeviceDpi;
        ctl.Size = new Size(180 * dpi / 96, 28 * dpi / 96);
        ctl.SetTabs(MakeTabs(("A", true), ("B", false), ("C", false)));
        Assert.Equal(3, ctl.MaxTabs);
        int plus = 0;
        int close = 0;
        ctl.PlusClicked += () => plus++;
        ctl.TabCloseClicked += _ => close++;
        SimulateMouseDown(ctl, 179 * dpi / 96, ctl.Height / 2);
        Assert.Equal(0, plus);
        ctl.Width = 480 * dpi / 96;
        ctl.SetTabs(MakeTabs(("A", true)));
        SimulateMouseDown(ctl, 110 * dpi / 96, ctl.Height / 2);
        Assert.Equal(0, close);
        SimulateMouseDown(ctl, 134 * dpi / 96, ctl.Height / 2);
        Assert.Equal(1, plus);
    }

    internal static void SaveVisual(Bitmap bitmap, string name)
    {
        var directory = Environment.GetEnvironmentVariable("CONNECTOR_SHELL_VISUAL_OUTPUT");
        if (string.IsNullOrWhiteSpace(directory)) return;
        System.IO.Directory.CreateDirectory(directory);
        bitmap.Save(System.IO.Path.Combine(directory, name), System.Drawing.Imaging.ImageFormat.Png);
    }

    // ── Constants matching the control's internal values ────────────
    private const int PreferredTabWidth = 120;
    private const int PlusButtonWidth = 28;
    private const int CloseGlyphSize = 12;

    private static readonly MethodInfo OnMouseDownMethod =
        typeof(Control).GetMethod("OnMouseDown",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>
    /// Simulates a left mouse-button click at the given coordinates.
    /// </summary>
    private static void SimulateMouseDown(Control ctl, int x, int y,
        MouseButtons button = MouseButtons.Left)
    {
        var args = new MouseEventArgs(button, 1, x, y, 0);
        OnMouseDownMethod.Invoke(ctl, new object[] { args });
    }

    /// <summary>
    /// Renders the control to a bitmap for pixel-level inspection.
    /// </summary>
    private static Bitmap RenderToBitmap(Control ctl)
    {
        var bmp = new Bitmap(ctl.Width, ctl.Height);
        ctl.DrawToBitmap(bmp, new Rectangle(0, 0, ctl.Width, ctl.Height));
        return bmp;
    }

    private static TabStripControl CreateControl(int width = 480, int height = 30, bool allowTabDrag = false)
    {
        var ctl = new TabStripControl
        {
            Width = width,
            Height = height,
            AllowTabDrag = allowTabDrag,
        };
        ctl.CreateControl();
        return ctl;
    }

    private static List<TabInfo> MakeTabs(params (string label, bool active)[] items)
    {
        var list = new List<TabInfo>();
        foreach (var (label, active) in items)
            list.Add(new TabInfo { Label = label, IsActive = active });
        return list;
    }

    // ── 1. Setting Tabs renders the correct number of tabs ─────────

    [WinFormsFact]
    public void SetTabs_RendersCorrectNumberOfTabs()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(
            ("Device A", true),
            ("Device B", false),
            ("Device C", false));

        ctl.SetTabs(tabs);

        // Each of the 3 tabs should occupy a distinct horizontal region.
        // Click the center of each tab and verify we get 3 distinct TabClicked events.
        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        var clickedIndices = new List<int>();
        ctl.TabClicked += idx => clickedIndices.Add(idx);

        for (int i = 0; i < tabs.Count; i++)
        {
            int centerX = i * tabWidth + tabWidth / 2;
            SimulateMouseDown(ctl, centerX, ctl.Height / 2);
        }

        Assert.Equal(new List<int> { 0, 1, 2 }, clickedIndices);
    }

    [WinFormsFact]
    public void SetTabs_Empty_NoEventsOnClick()
    {
        using var ctl = CreateControl();
        ctl.SetTabs(new List<TabInfo>());

        bool fired = false;
        ctl.TabClicked += _ => fired = true;
        ctl.TabCloseClicked += _ => fired = true;

        // Click somewhere -- nothing should happen
        SimulateMouseDown(ctl, 10, 15);
        Assert.False(fired);
    }

    [WinFormsFact]
    public void SetTabs_SingleTab_RendersOneTab()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(("Only Tab", true));
        ctl.SetTabs(tabs);

        var clickedIndices = new List<int>();
        ctl.TabClicked += idx => clickedIndices.Add(idx);

        int tabWidth = ComputeTabWidth(ctl.Width, 1);
        SimulateMouseDown(ctl, tabWidth / 2, ctl.Height / 2);

        Assert.Single(clickedIndices);
        Assert.Equal(0, clickedIndices[0]);
    }

    // ── 2. Clicking a tab fires TabClicked with correct index ──────

    [WinFormsFact]
    public void ClickTab_FiresTabClicked_WithCorrectIndex()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(
            ("Tab 0", true),
            ("Tab 1", false),
            ("Tab 2", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        int? firedIndex = null;
        ctl.TabClicked += idx => firedIndex = idx;

        // Click in the center of the second tab (index 1)
        int centerX = 1 * tabWidth + tabWidth / 2;
        SimulateMouseDown(ctl, centerX, ctl.Height / 2);

        Assert.Equal(1, firedIndex);
    }

    [WinFormsFact]
    public void ClickTab_LastTab_FiresCorrectIndex()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(
            ("A", false),
            ("B", false),
            ("C", true));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        int? firedIndex = null;
        ctl.TabClicked += idx => firedIndex = idx;

        // Click in the label area of the last tab (avoid close glyph)
        int labelX = 2 * tabWidth + 10;
        SimulateMouseDown(ctl, labelX, ctl.Height / 2);

        Assert.Equal(2, firedIndex);
    }

    [WinFormsFact]
    public void RightClick_DoesNotFireTabClicked()
    {
        using var ctl = CreateControl();
        ctl.SetTabs(MakeTabs(("Tab", true)));

        bool fired = false;
        ctl.TabClicked += _ => fired = true;

        // OnMouseDown filters on Left button only
        SimulateMouseDown(ctl, 60, 15, MouseButtons.Right);

        Assert.False(fired);
    }

    // ── 3. Clicking the close button fires TabCloseClicked ─────────

    [WinFormsFact]
    public void ClickCloseButton_FiresTabCloseClicked_WithCorrectIndex()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(
            ("Tab 0", true),
            ("Tab 1", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        int? closedIndex = null;
        ctl.TabCloseClicked += idx => closedIndex = idx;

        // Compute the center of the close glyph for tab 1
        var closeRect = GetCloseRect(1, tabWidth, ctl.Height);
        int closeX = closeRect.X + closeRect.Width / 2;
        int closeY = closeRect.Y + closeRect.Height / 2;
        SimulateMouseDown(ctl, closeX, closeY);

        Assert.Equal(1, closedIndex);
    }

    [WinFormsFact]
    public void ClickCloseButton_FirstTab_FiresCorrectIndex()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(
            ("Tab 0", true),
            ("Tab 1", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        int? closedIndex = null;
        ctl.TabCloseClicked += idx => closedIndex = idx;

        var closeRect = GetCloseRect(0, tabWidth, ctl.Height);
        int closeX = closeRect.X + closeRect.Width / 2;
        int closeY = closeRect.Y + closeRect.Height / 2;
        SimulateMouseDown(ctl, closeX, closeY);

        Assert.Equal(0, closedIndex);
    }

    [WinFormsFact]
    public void ClickCloseButton_SingleTab_DoesNotFireClose()
    {
        // When there is only one tab, the close glyph is not rendered
        // and the hit-test guard (_tabs.Count > 1) prevents the event.
        using var ctl = CreateControl();
        var tabs = MakeTabs(("Solo", true));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        bool closeFired = false;
        int? clickedIndex = null;
        ctl.TabCloseClicked += _ => closeFired = true;
        ctl.TabClicked += idx => clickedIndex = idx;

        // Click where the close glyph would be -- fires TabClicked, not Close
        var closeRect = GetCloseRect(0, tabWidth, ctl.Height);
        SimulateMouseDown(ctl, closeRect.X + closeRect.Width / 2,
                          closeRect.Y + closeRect.Height / 2);

        Assert.False(closeFired);
        Assert.Equal(0, clickedIndex);
    }

    [WinFormsFact]
    public void ClickCloseButton_DoesNotAlsoFireTabClicked()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(("A", true), ("B", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        bool tabClicked = false;
        bool closeFired = false;
        ctl.TabClicked += _ => tabClicked = true;
        ctl.TabCloseClicked += _ => closeFired = true;

        var closeRect = GetCloseRect(1, tabWidth, ctl.Height);
        SimulateMouseDown(ctl, closeRect.X + closeRect.Width / 2,
                          closeRect.Y + closeRect.Height / 2);

        Assert.True(closeFired);
        Assert.False(tabClicked);
    }

    // ── 4. Active tab is visually distinguished ────────────────────

    [WinFormsFact]
    public void ActiveTab_HasDifferentBackground_ThanInactive()
    {
        using var ctl = CreateControl();
        var tabs = MakeTabs(
            ("Active", true),
            ("Inactive", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        using var bmp = RenderToBitmap(ctl);

        // Sample a pixel in the interior of each tab (avoid borders/text).
        var activeColor = bmp.GetPixel(tabWidth / 2, ctl.Height / 2);
        var inactiveColor = bmp.GetPixel(tabWidth + tabWidth / 2, ctl.Height / 2);

        // They must be different colors.
        Assert.NotEqual(activeColor, inactiveColor);
    }

    [WinFormsFact]
    public void ActiveTab_HasSteelBlueAccentLine()
    {
        using var ctl = CreateControl(width: 480, height: 30);
        var tabs = MakeTabs(
            ("Active", true),
            ("Inactive", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        using var bmp = RenderToBitmap(ctl);

        // The active tab draws a SteelBlue (70,130,180) accent at y = Height - 1.
        var accentPixel = bmp.GetPixel(tabWidth / 2, ctl.Height - 1);

        // Check the blue channel is dominant and reasonably high.
        Assert.True(accentPixel.B > 150,
            $"Expected blue-dominant accent at bottom of active tab, got {accentPixel}");
        Assert.True(accentPixel.B > accentPixel.R,
            $"Expected B > R for SteelBlue accent, got R={accentPixel.R} B={accentPixel.B}");
    }

    [WinFormsFact]
    public void InactiveTab_DoesNotHaveSteelBlueAccent()
    {
        using var ctl = CreateControl(width: 480, height: 30);
        var tabs = MakeTabs(
            ("Active", true),
            ("Inactive", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        using var bmp = RenderToBitmap(ctl);

        // Sample the bottom pixel of the inactive tab (index 1).
        var pixel = bmp.GetPixel(tabWidth + tabWidth / 2, ctl.Height - 1);

        // Inactive tab should NOT have the SteelBlue accent.
        bool isSteelBlue = pixel.B > 150 && pixel.B > pixel.R;
        Assert.False(isSteelBlue,
            $"Inactive tab should not have SteelBlue accent, got {pixel}");
    }

    // ── 5. Tab text truncation when control is narrow ──────────────

    [WinFormsFact]
    public void NarrowControl_TruncatesTabText_WithEllipsis()
    {
        // Make the control extremely narrow so each tab gets very little space.
        // With 3 tabs in a 90px control, tabs are far too narrow for full text.
        using var ctl = CreateControl(width: 90, height: 30);
        var tabs = MakeTabs(
            ("Very Long Device Name Alpha", true),
            ("Very Long Device Name Beta", false),
            ("Very Long Device Name Gamma", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);

        // The tab width should be significantly less than PreferredTabWidth
        Assert.True(tabWidth < PreferredTabWidth,
            $"Tab width {tabWidth} should be less than {PreferredTabWidth} in narrow control");

        // Verify the control renders without throwing (EndEllipsis handles
        // truncation gracefully even at extreme widths).
        using var bmp = RenderToBitmap(ctl);
        Assert.NotNull(bmp);
    }

    [WinFormsFact]
    public void WideControl_TabsUsePreferredWidth()
    {
        // With 2 tabs in a 480px control, each should get the full 120px.
        using var ctl = CreateControl(width: 480, height: 30);
        var tabs = MakeTabs(("Tab A", true), ("Tab B", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        Assert.Equal(PreferredTabWidth, tabWidth);
    }

    [WinFormsFact]
    public void NarrowControl_TabWidthScalesDown()
    {
        // 4 tabs in a 200px control: available = 200 - 28 (plus) = 172,
        // tabWidth = min(120, 172/4) = 43.
        using var ctl = CreateControl(width: 200, height: 30);
        var tabs = MakeTabs(
            ("A", true), ("B", false), ("C", false), ("D", false));
        ctl.SetTabs(tabs);

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        Assert.True(tabWidth < PreferredTabWidth);
        Assert.True(tabWidth >= 1);

        // Each tab should still be clickable at its correct index.
        var clickedIndices = new List<int>();
        ctl.TabClicked += idx => clickedIndices.Add(idx);

        for (int i = 0; i < tabs.Count; i++)
            SimulateMouseDown(ctl, i * tabWidth + tabWidth / 2, ctl.Height / 2);

        Assert.Equal(new List<int> { 0, 1, 2, 3 }, clickedIndices);
    }

    [WinFormsFact]
    public void NarrowControl_TextIsTruncated_FullWidthShowsMore()
    {
        // Render the same text at two widths and confirm the narrow one
        // shows fewer non-background pixels (i.e., less text is visible).
        var tabs = MakeTabs(
            ("A Very Long Tab Label That Should Be Truncated", true));

        using var narrow = CreateControl(width: 80, height: 30);
        narrow.SetTabs(tabs);
        using var bmpNarrow = RenderToBitmap(narrow);

        using var wide = CreateControl(width: 480, height: 30);
        wide.SetTabs(tabs);
        using var bmpWide = RenderToBitmap(wide);

        // Count non-background pixels in a horizontal band through the text area.
        // The narrow rendering must have fewer text pixels than the wide one.
        int narrowTextPixels = CountNonBackgroundPixels(bmpNarrow, narrow.Height / 2);
        int wideTextPixels = CountNonBackgroundPixels(bmpWide, wide.Height / 2);

        Assert.True(narrowTextPixels < wideTextPixels,
            $"Narrow ({narrowTextPixels}px of text) should show less text than " +
            $"wide ({wideTextPixels}px)");
    }

    // ── Plus button ────────────────────────────────────────────────

    [WinFormsFact]
    public void ClickPlusButton_FiresPlusClicked()
    {
        using var ctl = CreateControl(width: 480, height: 30);
        var tabs = MakeTabs(("Tab 0", true));
        ctl.SetTabs(tabs);

        bool plusFired = false;
        ctl.PlusClicked += () => plusFired = true;

        int tabWidth = ComputeTabWidth(ctl.Width, tabs.Count);
        int plusX = tabs.Count * tabWidth + PlusButtonWidth / 2;
        SimulateMouseDown(ctl, plusX, ctl.Height / 2);

        Assert.True(plusFired);
    }

    [WinFormsFact]
    public void ClickBeyondAllTabs_DoesNotFireTabClicked()
    {
        using var ctl = CreateControl(width: 480, height: 30);
        var tabs = MakeTabs(("Tab 0", true));
        ctl.SetTabs(tabs);

        bool tabFired = false;
        ctl.TabClicked += _ => tabFired = true;

        // Click far to the right, well past the plus button
        SimulateMouseDown(ctl, ctl.Width - 1, ctl.Height / 2);

        Assert.False(tabFired);
    }

    // ── Helper methods mirroring the control's layout logic ────────

    private static int ComputeTabWidth(int controlWidth, int tabCount)
    {
        if (tabCount == 0) return PreferredTabWidth;
        int maxTabs = Math.Max(1, controlWidth / 60);
        bool plusVisible = tabCount < maxTabs;
        int available = plusVisible ? (controlWidth - PlusButtonWidth) : controlWidth;
        return Math.Min(PreferredTabWidth, Math.Max(1, available / tabCount));
    }

    private static Rectangle GetCloseRect(int tabIndex, int tabWidth, int controlHeight)
    {
        int x = tabIndex * tabWidth + tabWidth - CloseGlyphSize - 4;
        int y = (controlHeight - CloseGlyphSize) / 2;
        return new Rectangle(x, y, CloseGlyphSize, CloseGlyphSize);
    }

    /// <summary>
    /// Counts pixels in a single row that differ from the background color
    /// at (0, y), which is always background because tab content starts at x=6.
    /// </summary>
    private static int CountNonBackgroundPixels(Bitmap bmp, int row)
    {
        var bgColor = bmp.GetPixel(0, row);
        int count = 0;
        for (int x = 0; x < bmp.Width; x++)
        {
            if (bmp.GetPixel(x, row) != bgColor)
                count++;
        }
        return count;
    }
}
