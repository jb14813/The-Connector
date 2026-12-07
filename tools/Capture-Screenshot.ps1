Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Imaging;

public class WindowCapture
{
    [DllImport("user32.dll")]
    public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    public static Bitmap CaptureWindow(IntPtr hwnd, int padding, int extraRight, int extraBottom)
    {
        RECT rect;
        int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf(typeof(RECT)));
        if (hr != 0)
        {
            GetWindowRect(hwnd, out rect);
        }

        int x = Math.Max(0, rect.Left - padding);
        int y = Math.Max(0, rect.Top - padding);
        int w = (rect.Right - rect.Left) + (padding * 2) + extraRight;
        int h = (rect.Bottom - rect.Top) + (padding * 2) + extraBottom;

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }
        return bmp;
    }
}
"@ -ReferencedAssemblies System.Drawing, System.Drawing.Primitives, System.Runtime.InteropServices

$outputDir = Join-Path $PSScriptRoot "..\docs\ScreenShots"
if (-not (Test-Path $outputDir)) { New-Item -ItemType Directory -Path $outputDir -Force | Out-Null }

function Find-ConnectorWindow {
    $procs = Get-Process | Where-Object { $_.MainWindowTitle -like "*Connector*" -or $_.ProcessName -eq "TheConnector" }
    foreach ($p in $procs) {
        if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
            return $p.MainWindowHandle
        }
    }
    return [IntPtr]::Zero
}

# ── Screenshot list ──────────────────────────────────────────────────
$screenshots = @(
    #    Section: First Launch / Setup
    @{ Name = "01-first-launch-csv-missing";          Tip = "App first open, CSV missing state, most buttons disabled"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "02-settings-panel";                    Tip = "Settings panel: CSV path, tray toggle, shortcut buttons"; ExtraR = 200; ExtraB = 200 }
    @{ Name = "03-csv-browse-dialog";                 Tip = "File browser dialog selecting aircraft_ip_report.csv"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "04-main-view-ready";                   Tip = "Main view after CSV loaded, tail list populated, nothing selected"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Tail Selection & Search
    @{ Name = "05-tail-dropdown-open";                Tip = "Dropdown expanded showing the tail list"; ExtraR = 0;   ExtraB = 200 }
    @{ Name = "06-search-filter-active";              Tip = "Search box with partial text, dropdown filtered"; ExtraR = 0;   ExtraB = 200 }
    @{ Name = "07-tail-selected";                     Tip = "A tail selected, IP box populated, Ping button ready"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "08-right-click-copy-tail";             Tip = "Status label showing Copied after right-click on dropdown"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Connection Flow (Linux/SN Tail)
    @{ Name = "09-ping-working";                      Tip = "Working... animation with dots, Stop button visible"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "10-online-checking-ssh";               Tip = "Online! Checking SSH... status with ping time"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "11-ready-to-connect";                  Tip = "Green Ready! status, Connect button active"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "12-connected-linux";                   Tip = "Green Connected! with session buttons visible (FTP, VNC, Shell, etc)"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "13-disconnected";                      Tip = "Disconnected. gray status after clicking Disconnect"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Connection Flow (Windows Tail)
    @{ Name = "14-windows-tail-selected";             Tip = "Windows tail selected showing RDP-specific button layout"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "15-windows-tail-connected";            Tip = "Connected to Windows tail via RDP"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Credentials
    @{ Name = "16-credentials-panel";                 Tip = "Full credentials panel: SSH, CCS, and RDP fields"; ExtraR = 200; ExtraB = 200 }
    @{ Name = "17-credentials-gear-button";           Tip = "Main view showing where the gear/credentials button is"; ExtraR = 0;   ExtraB = 0 }

    #    Section: FTP Settings & Usage
    @{ Name = "18-ftp-settings-panel";                Tip = "FTP panel: local path, tail/daily checkboxes, CCS path"; ExtraR = 200; ExtraB = 200 }
    @{ Name = "19-ftp-local-path-browse";             Tip = "Folder browser selecting FTP local path"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "20-ftp-launch-fzconnector";            Tip = "FZConnector launched and connected (if possible)"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Logs Button
    @{ Name = "21-logs-create-tail-folder-prompt";    Tip = "Create folder? dialog for Windows tail with no log folder"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "22-logs-create-date-folder-prompt";    Tip = "Create today's log folder? dialog for Windows tail"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "23-logs-folder-opened";                Tip = "File Explorer opened in the created date folder"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "24-logs-no-folder-sn-tail";            Tip = "No folder found... Launch FTP message for SN tail"; ExtraR = 0;   ExtraB = 0 }

    #    Section: RDP Settings
    @{ Name = "25-rdp-settings-panel";                Tip = "RDP panel: resolution, smart sizing, clipboard, drives"; ExtraR = 200; ExtraB = 200 }
    @{ Name = "26-rdp-extra-folders-list";            Tip = "Drive mapping section with extra folders added"; ExtraR = 200; ExtraB = 200 }

    #    Section: Quick Links (QB, AssetPanda, FlightAware)
    @{ Name = "27-qbap-credentials-panel";            Tip = "QB+AP panel with Quickbase and AssetPanda credentials"; ExtraR = 200; ExtraB = 200 }
    @{ Name = "28-quicklink-buttons-dots-ready";      Tip = "DPL/EVMX/MXO/PCL/AP/FA buttons with green status dots"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "29-quicklink-buttons-dots-not-ready";  Tip = "Same buttons but dots gray/red (no credentials)"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Session Buttons (Connected)
    @{ Name = "30-session-buttons-linux";             Tip = "All session buttons for Linux tail: FTP, VNC, Shell, CCS, etc"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "31-router-browser";                    Tip = "Browser opened to router page"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Tray Behavior
    @{ Name = "32-minimize-to-tray-icon";             Tip = "System tray showing The Connector icon"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "33-tray-keep-session-dialog";          Tip = "Keep session running in tray? prompt"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "34-tray-right-click-menu";             Tip = "Tray icon right-click menu (Show / Exit)"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Shortcuts
    @{ Name = "35-desktop-shortcut-created";          Tip = "Desktop showing The Connector shortcut"; ExtraR = 0;   ExtraB = 0 }

    #    Section: Installation
    @{ Name = "36-installer-running";                 Tip = "Installer dialog during installation"; ExtraR = 0;   ExtraB = 0 }
    @{ Name = "37-installer-complete";                Tip = "Installation complete state"; ExtraR = 0;   ExtraB = 0 }
)

# ── Main loop ────────────────────────────────────────────────────────
Clear-Host
Write-Host ""
Write-Host "=== The Connector Screenshot Tool ===" -ForegroundColor Cyan
Write-Host ""
Write-Host "  Pick a number to capture. You get 3 seconds to set up the UI."
Write-Host "  Already-captured shots are marked with [done]."
Write-Host "  Type 'q' to quit, 'r' to retake, or Enter to refresh the list."
Write-Host ""

function Show-List {
    Write-Host ""
    Write-Host "  #   Status   Name" -ForegroundColor DarkGray
    Write-Host "  --  ------   ----" -ForegroundColor DarkGray
    $lastSection = ""
    for ($i = 0; $i -lt $screenshots.Count; $i++) {
        $s = $screenshots[$i]
        $num = ($i + 1).ToString().PadLeft(2)
        $exists = Test-Path (Join-Path $outputDir "$($s.Name).png")
        $status = if ($exists) { "[done]" } else { "      " }
        $color = if ($exists) { "DarkGreen" } else { "White" }

        # Section headers based on number ranges
        $section = switch -Wildcard ($s.Name) {
            "01-*" { "First Launch / Setup" }
            "02-*" { "First Launch / Setup" }
            "03-*" { "First Launch / Setup" }
            "04-*" { "First Launch / Setup" }
            "05-*" { "Tail Selection & Search" }
            "06-*" { "Tail Selection & Search" }
            "07-*" { "Tail Selection & Search" }
            "08-*" { "Tail Selection & Search" }
            "09-*" { "Connection Flow (Linux/SN)" }
            "10-*" { "Connection Flow (Linux/SN)" }
            "11-*" { "Connection Flow (Linux/SN)" }
            "12-*" { "Connection Flow (Linux/SN)" }
            "13-*" { "Connection Flow (Linux/SN)" }
            "14-*" { "Connection Flow (Windows)" }
            "15-*" { "Connection Flow (Windows)" }
            "16-*" { "Credentials" }
            "17-*" { "Credentials" }
            "18-*" { "FTP Settings & Usage" }
            "19-*" { "FTP Settings & Usage" }
            "20-*" { "FTP Settings & Usage" }
            "21-*" { "Logs Button" }
            "22-*" { "Logs Button" }
            "23-*" { "Logs Button" }
            "24-*" { "Logs Button" }
            "25-*" { "RDP Settings" }
            "26-*" { "RDP Settings" }
            "27-*" { "Quick Links" }
            "28-*" { "Quick Links" }
            "29-*" { "Quick Links" }
            "30-*" { "Session Buttons" }
            "31-*" { "Session Buttons" }
            "32-*" { "Tray Behavior" }
            "33-*" { "Tray Behavior" }
            "34-*" { "Tray Behavior" }
            "35-*" { "Shortcuts" }
            "36-*" { "Installation" }
            "37-*" { "Installation" }
            default { "" }
        }
        if ($section -ne $lastSection) {
            Write-Host ""
            Write-Host "  --- $section ---" -ForegroundColor Cyan
            $lastSection = $section
        }

        Write-Host "  $num  $status  " -NoNewline -ForegroundColor $color
        Write-Host $s.Name -ForegroundColor $color
    }
    Write-Host ""

    $doneCount = ($screenshots | Where-Object { Test-Path (Join-Path $outputDir "$($_.Name).png") }).Count
    Write-Host "  Progress: $doneCount / $($screenshots.Count)" -ForegroundColor Cyan
    Write-Host ""
}

Show-List

while ($true) {
    Write-Host "Enter # (or 'q' to quit, Enter to refresh): " -NoNewline -ForegroundColor Yellow
    $input_val = Read-Host
    if ($input_val -eq 'q' -or $input_val -eq 'quit') { break }
    if ([string]::IsNullOrWhiteSpace($input_val)) {
        Clear-Host
        Write-Host ""
        Write-Host "=== The Connector Screenshot Tool ===" -ForegroundColor Cyan
        Show-List
        continue
    }

    $idx = 0
    if (-not [int]::TryParse($input_val, [ref]$idx) -or $idx -lt 1 -or $idx -gt $screenshots.Count) {
        Write-Host "  Invalid number. Enter 1-$($screenshots.Count)." -ForegroundColor Red
        continue
    }

    $shot = $screenshots[$idx - 1]
    $filePath = Join-Path $outputDir "$($shot.Name).png"
    $exists = Test-Path $filePath

    Write-Host ""
    Write-Host "  [$idx] $($shot.Name)" -ForegroundColor White
    Write-Host "  Setup: $($shot.Tip)" -ForegroundColor DarkYellow

    if ($exists) {
        Write-Host "  (Already captured - will overwrite)" -ForegroundColor DarkGray
    }

    $hwnd = Find-ConnectorWindow
    if ($hwnd -eq [IntPtr]::Zero) {
        Write-Host "  ERROR: Cannot find The Connector window. Is the app running?" -ForegroundColor Red
        Write-Host ""
        continue
    }

    # Bring window to front
    if ([WindowCapture]::IsIconic($hwnd)) {
        [WindowCapture]::ShowWindow($hwnd, 9) | Out-Null
    }
    [WindowCapture]::SetForegroundWindow($hwnd) | Out-Null

    # Countdown
    Write-Host "  Capturing in: " -NoNewline -ForegroundColor Cyan
    for ($i = 3; $i -ge 1; $i--) {
        Write-Host "$i.. " -NoNewline -ForegroundColor White
        Start-Sleep -Seconds 1
    }

    $exR = if ($shot.ExtraR) { $shot.ExtraR } else { 0 }
    $exB = if ($shot.ExtraB) { $shot.ExtraB } else { 0 }
    $bmp = [WindowCapture]::CaptureWindow($hwnd, 2, $exR, $exB)
    $bmp.Save($filePath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()

    $overflow = @()
    if ($exR -gt 0) { $overflow += "+${exR}px right" }
    if ($exB -gt 0) { $overflow += "+${exB}px bottom" }
    if ($overflow.Count -gt 0) {
        Write-Host "Saved! ($($overflow -join ', '))" -ForegroundColor Green
    } else {
        Write-Host "Saved!" -ForegroundColor Green
    }
    Write-Host ""
}

Write-Host ""
$doneCount = ($screenshots | Where-Object { Test-Path (Join-Path $outputDir "$($_.Name).png") }).Count
Write-Host "Done. $doneCount / $($screenshots.Count) screenshots captured." -ForegroundColor Cyan
Write-Host "Output: $outputDir" -ForegroundColor DarkGray
Write-Host ""
