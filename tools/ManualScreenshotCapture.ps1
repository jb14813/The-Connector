# Image half of tools/New-ManualScreenshots.ps1. Finds The Connector's own
# windows, renders each one with PrintWindow and stitches them onto a single
# transparent canvas where they sit on screen, so a manual screenshot holds
# the app and nothing behind it. Dot-source this file; nothing runs on load.
Add-Type -AssemblyName System.Drawing

# Windows 11 rounds a window's corners unless the window opts out. DWM picks
# the radius from the window's corner preference (DWMWA_WINDOW_CORNER_PREFERENCE):
# 0 = default, which rounds only a window with a caption or sizing frame;
# 1 = never; 2 = round (8 px); 3 = round small (4 px). The radii are 96-dpi
# pixels, scaled to the DPI of the monitor the window is on.
function Get-CornerRadius {
    param([int]$CornerPreference, [bool]$HasFrame, [int]$Dpi)
    $logical = switch ($CornerPreference) {
        1 { 0 }
        2 { 8 }
        3 { 4 }
        default { if ($HasFrame) { 8 } else { 0 } }
    }
    if ($Dpi -le 0) { $Dpi = 96 }
    return [int][Math]::Round($logical * $Dpi / 96.0)
}

# Copies an image into a new ARGB bitmap and cuts the four corners to a
# quarter circle of the given radius. Each corner pixel's alpha is its share
# of the circle (4x4 samples), so the edge is smooth like DWM draws it. The
# pixels themselves are copied exactly; only corner alpha changes.
function New-RoundedImage {
    param([Parameter(Mandatory)][System.Drawing.Image]$Image, [Parameter(Mandatory)][int]$Radius)
    $width = $Image.Width
    $height = $Image.Height
    $result = [System.Drawing.Bitmap]::new($width, $height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($result)
    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        $bounds = [System.Drawing.Rectangle]::new(0, 0, $width, $height)
        $graphics.DrawImage($Image, $bounds, $bounds, [System.Drawing.GraphicsUnit]::Pixel)
    }
    finally { $graphics.Dispose() }

    # A radius larger than half the window would make the corners overlap.
    $radius = [Math]::Min($Radius, [Math]::Floor([Math]::Min($width, $height) / 2))
    for ($j = 0; $j -lt $radius; $j++) {
        for ($i = 0; $i -lt $radius; $i++) {
            # Coverage of pixel (i, j) in the top-left corner by the circle
            # centred on (radius, radius); the other corners are mirrors of it.
            $inside = 0
            for ($sy = 0; $sy -lt 4; $sy++) {
                for ($sx = 0; $sx -lt 4; $sx++) {
                    $dx = $i + ($sx + 0.5) / 4 - $radius
                    $dy = $j + ($sy + 0.5) / 4 - $radius
                    if ($dx * $dx + $dy * $dy -le $radius * $radius) { $inside++ }
                }
            }
            if ($inside -eq 16) { continue }
            foreach ($corner in @(@($i, $j), @(($width - 1 - $i), $j), @($i, ($height - 1 - $j)), @(($width - 1 - $i), ($height - 1 - $j)))) {
                $pixel = $result.GetPixel($corner[0], $corner[1])
                $alpha = [int][Math]::Round($pixel.A * $inside / 16.0)
                $result.SetPixel($corner[0], $corner[1], [System.Drawing.Color]::FromArgb($alpha, $pixel.R, $pixel.G, $pixel.B))
            }
        }
    }
    return $result
}

# Stitches window images onto one 32bpp ARGB canvas sized to their union.
# Layers paint in the order given (bottom of the Z order first), each at its
# screen position, so a dialog drawn after the main window covers it just as
# on screen. A layer with Radius > 0 gets round corners. Anything no window
# covers stays fully transparent.
function Merge-WindowLayers {
    param([Parameter(Mandatory)][object[]]$Layers)
    $left = ($Layers | ForEach-Object { $_.Left } | Measure-Object -Minimum).Minimum
    $top = ($Layers | ForEach-Object { $_.Top } | Measure-Object -Minimum).Minimum
    $right = ($Layers | ForEach-Object { $_.Left + $_.Image.Width } | Measure-Object -Maximum).Maximum
    $bottom = ($Layers | ForEach-Object { $_.Top + $_.Image.Height } | Measure-Object -Maximum).Maximum
    $canvas = [System.Drawing.Bitmap]::new([int]($right - $left), [int]($bottom - $top), [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($canvas)
    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        foreach ($layer in $Layers) {
            $image = $layer.Image
            $rounded = $null
            if ($layer.Radius -gt 0) {
                $rounded = New-RoundedImage -Image $image -Radius $layer.Radius
                $image = $rounded
            }
            try {
                $source = [System.Drawing.Rectangle]::new(0, 0, $image.Width, $image.Height)
                $target = [System.Drawing.Rectangle]::new([int]($layer.Left - $left), [int]($layer.Top - $top), $image.Width, $image.Height)
                $graphics.DrawImage($image, $target, $source, [System.Drawing.GraphicsUnit]::Pixel)
            }
            finally {
                if ($rounded) { $rounded.Dispose() }
            }
        }
    }
    finally { $graphics.Dispose() }
    return $canvas
}

# Loads the Win32 calls the capture and the driver need. Also makes this
# thread per-monitor DPI aware, so window rectangles, UI Automation bounds and
# PrintWindow all use the same physical pixels on every monitor.
function Initialize-CaptureNative {
    Add-Type -AssemblyName System.Windows.Forms
    if (-not ('ManualShots.Native' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace ManualShots {
public static class Native {
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

    public static string ClassOf(IntPtr hwnd) { var text = new StringBuilder(256); GetClassName(hwnd, text, 256); return text.ToString(); }
    public static string TitleOf(IntPtr hwnd) { var text = new StringBuilder(512); GetWindowText(hwnd, text, 512); return text.ToString(); }

    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr hwnd);

    // The direct child windows of a window (EnumChildWindows also returns
    // grandchildren, so keep only those whose parent is this window).
    public static IntPtr[] ChildWindows(IntPtr parent) {
        var children = new System.Collections.Generic.List<IntPtr>();
        EnumChildWindows(parent, delegate (IntPtr hwnd, IntPtr lParam) { if (GetParent(hwnd) == parent) children.Add(hwnd); return true; }, IntPtr.Zero);
        return children.ToArray();
    }

    // Every top-level window in Z order, topmost first.
    public static IntPtr[] TopLevelWindows() {
        var windows = new System.Collections.Generic.List<IntPtr>();
        EnumWindows(delegate (IntPtr hwnd, IntPtr lParam) { windows.Add(hwnd); return true; }, IntPtr.Zero);
        return windows.ToArray();
    }

    static IntPtr Point(int x, int y) { return (IntPtr)((y << 16) | (x & 0xFFFF)); }

    // Left click, or double-click, posted straight to a window at client
    // coordinates. It still arrives while the screen is locked, when real
    // mouse input goes to the lock screen instead.
    public static void PostClick(IntPtr hwnd, int x, int y, bool twice) {
        PostMessage(hwnd, 0x0201, (IntPtr)1, Point(x, y));   // WM_LBUTTONDOWN
        PostMessage(hwnd, 0x0202, IntPtr.Zero, Point(x, y)); // WM_LBUTTONUP
        if (twice) {
            PostMessage(hwnd, 0x0203, (IntPtr)1, Point(x, y));   // WM_LBUTTONDBLCLK
            PostMessage(hwnd, 0x0202, IntPtr.Zero, Point(x, y)); // WM_LBUTTONUP
        }
    }

    // Presses a message-box button by its command id (IDOK 1, IDCANCEL 2,
    // IDYES 6, IDNO 7) without waiting for the app to finish handling it.
    public static void Command(IntPtr dialog, int id) { PostMessage(dialog, 0x0111, (IntPtr)id, IntPtr.Zero); }

    // Asks a window to close the way its title-bar X does.
    public static void Close(IntPtr hwnd) { PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero); }
}
}
'@
    }
    # -4 = DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2. The process call fails
    # harmlessly when the host exe already chose an awareness; the thread call
    # still applies.
    [void][ManualShots.Native]::SetProcessDpiAwarenessContext([IntPtr]::new(-4))
    [void][ManualShots.Native]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
}

# Every visible top-level window owned by the given processes, topmost first,
# with the rectangle DWM actually shows (no invisible resize borders) and the
# corner radius Windows 11 gives it. Skips tooltips, cloaked windows, and
# anything off every monitor such as WebView2's hidden host at -32000.
function Get-AppWindows {
    param([Parameter(Mandatory)][int[]]$ProcessIds)
    $screen = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $windows = @()
    foreach ($hwnd in [ManualShots.Native]::TopLevelWindows()) {
        $processId = [uint32]0
        [void][ManualShots.Native]::GetWindowThreadProcessId($hwnd, [ref]$processId)
        if ($ProcessIds -notcontains [int]$processId) { continue }
        if (-not [ManualShots.Native]::IsWindowVisible($hwnd) -or [ManualShots.Native]::IsIconic($hwnd)) { continue }
        $cloaked = 0
        if ([ManualShots.Native]::DwmGetWindowAttribute($hwnd, 14, [ref]$cloaked, 4) -eq 0 -and $cloaked -ne 0) { continue }
        $class = [ManualShots.Native]::ClassOf($hwnd)
        if ($class -eq 'tooltips_class32') { continue }

        $windowRect = New-Object ManualShots.Native+RECT
        [void][ManualShots.Native]::GetWindowRect($hwnd, [ref]$windowRect)
        $frame = New-Object ManualShots.Native+RECT
        # 9 = DWMWA_EXTENDED_FRAME_BOUNDS, the window as drawn on screen.
        if ([ManualShots.Native]::DwmGetWindowAttribute($hwnd, 9, [ref]$frame, 16) -ne 0) { $frame = $windowRect }
        if (($frame.Right - $frame.Left) -lt 4 -or ($frame.Bottom - $frame.Top) -lt 4) { continue }
        if ($frame.Right -le $screen.Left -or $frame.Left -ge $screen.Right -or
            $frame.Bottom -le $screen.Top -or $frame.Top -ge $screen.Bottom) { continue }

        $style = [ManualShots.Native]::GetWindowLong($hwnd, -16)
        $hasFrame = (($style -band 0x00C00000) -eq 0x00C00000) -or (($style -band 0x00040000) -ne 0)   # WS_CAPTION or WS_THICKFRAME
        $maximized = ($style -band 0x01000000) -ne 0                                                  # WS_MAXIMIZE
        $preference = 0
        # 33 = DWMWA_WINDOW_CORNER_PREFERENCE; left at default when unreadable.
        if ([ManualShots.Native]::DwmGetWindowAttribute($hwnd, 33, [ref]$preference, 4) -ne 0) { $preference = 0 }
        $dpi = [int][ManualShots.Native]::GetDpiForWindow($hwnd)
        $radius = if ($maximized) { 0 } else { Get-CornerRadius -CornerPreference $preference -HasFrame $hasFrame -Dpi $dpi }

        $windows += [pscustomobject]@{
            Hwnd = $hwnd
            ProcessId = [int]$processId
            Class = $class
            Title = [ManualShots.Native]::TitleOf($hwnd)
            Frame = $frame
            WindowRect = $windowRect
            Dpi = $dpi
            CornerPreference = $preference
            Radius = $radius
        }
    }
    return $windows
}

# Renders one window with PrintWindow and crops it to the frame DWM shows.
# PW_RENDERFULLCONTENT (2) includes DirectComposition and hosted content, and
# works while the window is covered by other windows.
function Get-WindowImage {
    param([Parameter(Mandatory)]$Window)
    $windowRect = $Window.WindowRect
    $frame = $Window.Frame
    # 32bpp RGB so every rendered pixel comes out opaque; transparency is only
    # ever what the canvas leaves uncovered.
    $full = [System.Drawing.Bitmap]::new($windowRect.Right - $windowRect.Left, $windowRect.Bottom - $windowRect.Top, [System.Drawing.Imaging.PixelFormat]::Format32bppRgb)
    $graphics = [System.Drawing.Graphics]::FromImage($full)
    $hdc = $graphics.GetHdc()
    try { $printed = [ManualShots.Native]::PrintWindow($Window.Hwnd, $hdc, 2) }
    finally { $graphics.ReleaseHdc($hdc); $graphics.Dispose() }
    if (-not $printed) {
        $full.Dispose()
        throw "PrintWindow failed for '$($Window.Title)' ($($Window.Class))"
    }

    $crop = [System.Drawing.Bitmap]::new($frame.Right - $frame.Left, $frame.Bottom - $frame.Top, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($crop)
    try {
        $source = [System.Drawing.Rectangle]::new($frame.Left - $windowRect.Left, $frame.Top - $windowRect.Top, $crop.Width, $crop.Height)
        $target = [System.Drawing.Rectangle]::new(0, 0, $crop.Width, $crop.Height)
        $graphics.DrawImage($full, $target, $source, [System.Drawing.GraphicsUnit]::Pixel)
    }
    finally { $graphics.Dispose(); $full.Dispose() }
    return $crop
}

# Captures every visible window of the given processes into one transparent
# PNG. Returns the size and the windows it used, topmost first.
function Save-AppWindowsPng {
    param([Parameter(Mandatory)][int[]]$ProcessIds, [Parameter(Mandatory)][string]$Path)
    $windows = @(Get-AppWindows -ProcessIds $ProcessIds)
    if ($windows.Count -eq 0) { throw 'No visible windows to capture.' }
    $images = @()
    try {
        $layers = @()
        # Bottom of the Z order first, so windows above paint over it.
        for ($index = $windows.Count - 1; $index -ge 0; $index--) {
            $window = $windows[$index]
            $image = Get-WindowImage -Window $window
            $images += $image
            $layers += [pscustomobject]@{ Image = $image; Left = $window.Frame.Left; Top = $window.Frame.Top; Radius = $window.Radius }
        }
        $canvas = Merge-WindowLayers -Layers $layers
        try {
            $canvas.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
            return [pscustomobject]@{ Path = $Path; Width = $canvas.Width; Height = $canvas.Height; Windows = $windows }
        }
        finally { $canvas.Dispose() }
    }
    finally {
        foreach ($image in $images) { $image.Dispose() }
    }
}
