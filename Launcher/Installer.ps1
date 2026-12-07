param([switch]$update)

<#
  Installer script intended to be packaged with ps2exe.

  Flow:
  1. Legacy cleanup
     - If installed TheConnector.exe is missing or below v7.0.0, clear old app data.
     - Preserve the active installer lock and terminal/FileZilla customizations.
  2. Is app running?
     a. If -update flag: skip focus (app launched us).
     b. If no flag and running: Launch local exe (triggers mutex focus). Flag as "Running".
     c. If not running: Flag as "Not Running".
  3. Version Check
     a. Current: If "Not Running", Launch. Exit.
     b. Outdated:
         - If "Running": Prompt user (YesNo). If Yes: force-stop app, Robocopy.
         - If "Not Running": Robocopy. Proceed to Paths.
  4. Default Files
     - Seed missing app JSON files from Defaults\app (or Defaults).
     - Add new terminal commands and FZConnector bookmarks without replacing user changes.
     - Remember supplied defaults so later updates do not restore deleted items.
  5. Paths.json Check
     - If exists: Check entries. If invalid/missing, overwrite ONLY that entry.
     - If missing: Create default.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$installerVersion = '8.1.0'
$legacyCleanupThreshold = [Version]'7.0.0'

# --- 1. SETUP PATHS ---
function Get-InstallerPath {
    try {
        $p = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
        if (-not [string]::IsNullOrWhiteSpace($p)) { return $p }
    } catch { }
    if (-not [string]::IsNullOrWhiteSpace($PSCommandPath)) { return $PSCommandPath }
    if (-not [string]::IsNullOrWhiteSpace($MyInvocation.MyCommand.Path)) { return $MyInvocation.MyCommand.Path }
    return $null
}

$installerPath = Get-InstallerPath
if (-not $installerPath) { throw "Could not resolve installer path." }
$installerRoot = Split-Path -Parent $installerPath

# Source Files
$sourceReportsCsv = Join-Path $installerRoot 'Reports\aircraft_ip_report.csv'
$sourceCopyCsv = Join-Path $installerRoot 'Reports\copy_station_info.csv'   # v7.9.2 Copy companion inventory
$sourceAppRoot = Join-Path $installerRoot 'TheConnector'
$defaultsRoot = Join-Path $installerRoot 'Defaults'
$defaultsAppRoot = Join-Path $defaultsRoot 'app'
$defaultsFzcRoot = Join-Path $defaultsRoot 'fzc'
$payloadExe = Join-Path $sourceAppRoot 'TheConnector.payload'

# Target Locations
$settingsRoot = Join-Path $env:LOCALAPPDATA 'TheConnector'
$legacySettingsRoot = Join-Path $env:APPDATA 'TheConnector'
$logPath = Join-Path $settingsRoot 'installer.log'
$pathsPath = Join-Path $settingsRoot 'paths.json'
$legacyPathsPath = Join-Path $legacySettingsRoot 'paths.json'
$fzConnectorSettingsRoot = Join-Path $settingsRoot 'fzconnector'
$fzConnectorConfigPath = Join-Path $fzConnectorSettingsRoot 'fzconnector.xml'
$installRoot = Join-Path $env:LOCALAPPDATA 'TheConnector\App'
$installedExe = Join-Path $installRoot 'TheConnector.exe'

# Ensure Log Dir
if (-not (Test-Path $settingsRoot)) { New-Item -ItemType Directory -Path $settingsRoot -Force | Out-Null }

# Prevent concurrent installer instances
$lockFilePath = Join-Path $settingsRoot 'installer.lock'
try {
    $script:lockFile = [System.IO.File]::Open($lockFilePath, 'OpenOrCreate', 'ReadWrite', 'None')
} catch {
    # Another installer instance owns the lock. Tell the user explicitly so
    # they stop double-clicking the installer during a long update. The
    # message MUST stay inside this catch -- the second process has not
    # acquired $script:lockFile and must not fall into the outer
    # try/finally cleanup path.
    try {
        Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
        [System.Windows.Forms.MessageBox]::Show(
            $null,
            'The Connector installer is already running. Please wait for it to finish.',
            'The Connector Installer',
            [System.Windows.Forms.MessageBoxButtons]::OK,
            [System.Windows.Forms.MessageBoxIcon]::Information,
            [System.Windows.Forms.MessageBoxDefaultButton]::Button1,
            [System.Windows.Forms.MessageBoxOptions]::DefaultDesktopOnly
        ) | Out-Null
    } catch {
        # Best-effort: if WinForms cannot load, exit silently rather than throw.
    }
    exit
}

try { # Ensure lock file is released on all exit paths (throw, exit, completion)

# Rotate log if over 1MB
if (Test-Path $logPath) {
    $logSize = (Get-Item $logPath).Length
    if ($logSize -gt 1MB) {
        try {
            $oldLog = "$logPath.old"
            Move-Item -Path $logPath -Destination $oldLog -Force
        } catch {}
    }
}

function Write-Log([string] $message) {
    try {
        $timestamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
        Add-Content -Path $logPath -Value "$timestamp $message" -Encoding UTF8
    } catch {}
}

# --- Progress UI (visible during long install/update work) ---
# A single topmost marquee dialog the installer shows while it copies the
# payload, verifies it, applies defaults, and launches the app. The dialog
# is created lazily so the current-version fast path stays silent.

# Initialize $script: state up front. Set-StrictMode -Version Latest is
# active for this script, so any conditional that reads an undeclared
# $script: variable throws. These four declarations must run at script
# top level before any helper is invoked.
$script:progressUiReady = $false
$script:progressForm = $null
$script:progressLabel = $null
$script:progressBar = $null

function Initialize-ProgressUi {
    if ($script:progressUiReady) { return }
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.Drawing -ErrorAction SilentlyContinue

    $form = New-Object System.Windows.Forms.Form
    $form.Text = 'Updating The Connector'
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::FixedDialog
    $form.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
    $form.TopMost = $true
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.ControlBox = $false
    $form.ShowInTaskbar = $true
    $form.ClientSize = New-Object System.Drawing.Size(420, 110)

    $label = New-Object System.Windows.Forms.Label
    $label.Text = 'Preparing update...'
    $label.AutoSize = $false
    $label.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
    $label.Location = New-Object System.Drawing.Point(20, 20)
    $label.Size = New-Object System.Drawing.Size(380, 24)
    $form.Controls.Add($label)

    $bar = New-Object System.Windows.Forms.ProgressBar
    $bar.Style = [System.Windows.Forms.ProgressBarStyle]::Marquee
    $bar.MarqueeAnimationSpeed = 30
    $bar.Location = New-Object System.Drawing.Point(20, 55)
    $bar.Size = New-Object System.Drawing.Size(380, 24)
    $form.Controls.Add($bar)

    $script:progressForm = $form
    $script:progressLabel = $label
    $script:progressBar = $bar
    $script:progressUiReady = $true
}

function Show-ProgressUi([string]$initialStatus) {
    Initialize-ProgressUi
    if ($initialStatus) { $script:progressLabel.Text = $initialStatus }
    if (-not $script:progressForm.Visible) {
        $script:progressForm.Show() | Out-Null
        $script:progressForm.Refresh()
        [System.Windows.Forms.Application]::DoEvents()
    }
}

function Set-ProgressStatus([string]$status) {
    if (-not $script:progressUiReady) { return }
    if (-not $script:progressForm.Visible) { return }
    $script:progressLabel.Text = $status
    $script:progressLabel.Refresh()
    [System.Windows.Forms.Application]::DoEvents()
    Write-Log "Stage: $status"
}

function Close-ProgressUi {
    if (-not $script:progressUiReady) { return }
    try {
        if ($script:progressForm -and -not $script:progressForm.IsDisposed) {
            $script:progressForm.Close()
            $script:progressForm.Dispose()
        }
    } catch {
        # Best-effort: never let UI teardown mask a real installer error.
    }
    $script:progressForm = $null
    $script:progressLabel = $null
    $script:progressBar = $null
    $script:progressUiReady = $false
}

# Start robocopy hidden, poll until it exits, pump WinForms messages so the
# progress dialog stays responsive. Returns the robocopy exit code.
function Invoke-RobocopyWithProgress([string]$source, [string]$target) {
    $rcArgs = "`"$source`" `"$target`" /MIR /FFT /R:1 /W:1 /NJH /NJS /NDL /NFL"
    $proc = Start-Process -FilePath 'robocopy.exe' -ArgumentList $rcArgs -WindowStyle Hidden -PassThru
    while (-not $proc.HasExited) {
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 100
    }
    return $proc.ExitCode
}

# 2026-05-20 (v7.1.2): Build a custom Yes/No dialog and position it
# manually centered on the Connector window. The v7.1.1 attempt used
# MessageBox.Show with an IWin32Window adapter pointing at the
# Connector's HWND; that worked in vanilla PowerShell but did not
# center under ps2exe-compiled runtime (cross-process owner not
# honored or the adapter type failed to compile silently). Building
# our own modal Form and using GetWindowRect to position it sidesteps
# both issues. Falls back to the original screen-centered MessageBox
# when the Connector isn't running.
function Show-CenteredYesNo($text, $title) {
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.Drawing -ErrorAction SilentlyContinue

    if (-not ([System.Management.Automation.PSTypeName]'ConnectorWin32').Type) {
        try {
            Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class ConnectorWin32 {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@ -ErrorAction Stop
        } catch {
            Write-Log "Centered popup: Add-Type compilation failed: $($_.Exception.Message)"
            return $null
        }
    }

    $proc = Get-Process -Name 'TheConnector' -ErrorAction SilentlyContinue |
            Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and -not $_.HasExited } |
            Select-Object -First 1
    if (-not $proc) {
        Write-Log "Centered popup: TheConnector process not found, will fall back."
        return $null
    }

    $hwnd = $proc.MainWindowHandle
    if ([ConnectorWin32]::IsIconic($hwnd)) {
        [ConnectorWin32]::ShowWindow($hwnd, 9) | Out-Null  # SW_RESTORE = 9
    }
    [ConnectorWin32]::SetForegroundWindow($hwnd) | Out-Null

    $rect = New-Object ConnectorWin32+RECT
    $gotRect = [ConnectorWin32]::GetWindowRect($hwnd, [ref]$rect)
    if (-not $gotRect) {
        Write-Log "Centered popup: GetWindowRect failed for hwnd=$hwnd, falling back."
        return $null
    }
    $connW = $rect.Right - $rect.Left
    $connH = $rect.Bottom - $rect.Top
    Write-Log "Centered popup: Connector hwnd=$hwnd rect=$($rect.Left),$($rect.Top),$($rect.Right),$($rect.Bottom) size=${connW}x${connH}"

    # Build modal Yes/No dialog. Dimensions are computed from the
    # actual text size so short prompts ("Update now?") stay compact
    # and long prompts wrap cleanly. The 7.1.2 dialog hardcoded
    # 420x130 which left a large empty band below short text.
    $form = New-Object System.Windows.Forms.Form
    $form.Text = $title
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::FixedDialog
    $form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.ShowInTaskbar = $false
    $form.TopMost = $true

    # Use the system MessageBox font for parity with native dialogs.
    $font = [System.Drawing.SystemFonts]::MessageBoxFont
    $form.Font = $font

    $padX = 16
    $padY = 16
    $gapTextToButtons = 16
    $btnW = 88
    $btnH = 30
    $btnGap = 8
    $buttonsRowW = ($btnW * 2) + $btnGap
    $maxLabelW = 480

    # Let the Label itself decide how to render: AutoSize + MaximumSize
    # makes WinForms size the label to its actual wrapped text. The
    # previous 7.1.3 attempt used TextRenderer.MeasureText with the
    # WordBreak flag and trusted its size — but the measurer wraps at
    # different break points than Label's own DrawText path, so short
    # trailing words ("now?") fell outside the measured width and got
    # clipped. Letting the Label measure itself and then reading
    # label.PreferredSize avoids the mismatch entirely.
    $label = New-Object System.Windows.Forms.Label
    $label.Font = $font
    $label.AutoSize = $true
    $label.MaximumSize = New-Object System.Drawing.Size($maxLabelW, 0)
    $label.Text = $text
    $label.Location = New-Object System.Drawing.Point($padX, $padY)
    $label.TextAlign = [System.Drawing.ContentAlignment]::TopLeft
    $form.Controls.Add($label)

    # Reading PreferredSize forces a layout pass so the values below
    # reflect the actual rendered dimensions, not the default empty
    # size the label had before being added to the form.
    $labelSize = $label.PreferredSize
    $contentW = [Math]::Max($labelSize.Width, $buttonsRowW)
    $clientW = $contentW + ($padX * 2)
    $clientH = $padY + $labelSize.Height + $gapTextToButtons + $btnH + $padY
    $form.ClientSize = New-Object System.Drawing.Size($clientW, $clientH)

    # Buttons: horizontally centered as a [Yes][No] pair at the
    # bottom of the dialog (v7.1.5 — was right-aligned in v7.1.4).
    $btnY = $clientH - $padY - $btnH
    $btnYesX = [int](($clientW - $buttonsRowW) / 2)
    $btnNoX = $btnYesX + $btnW + $btnGap

    $btnYes = New-Object System.Windows.Forms.Button
    $btnYes.Font = $font
    $btnYes.Text = 'Yes'
    $btnYes.Size = New-Object System.Drawing.Size($btnW, $btnH)
    $btnYes.Location = New-Object System.Drawing.Point($btnYesX, $btnY)
    $btnYes.DialogResult = [System.Windows.Forms.DialogResult]::Yes
    $form.Controls.Add($btnYes)
    $form.AcceptButton = $btnYes

    $btnNo = New-Object System.Windows.Forms.Button
    $btnNo.Font = $font
    $btnNo.Text = 'No'
    $btnNo.Size = New-Object System.Drawing.Size($btnW, $btnH)
    $btnNo.Location = New-Object System.Drawing.Point($btnNoX, $btnY)
    $btnNo.DialogResult = [System.Windows.Forms.DialogResult]::No
    $form.Controls.Add($btnNo)
    $form.CancelButton = $btnNo

    # Center on Connector window. Form.Width/Height include the
    # non-client frame so the math nests cleanly inside the outer rect.
    $form.Location = New-Object System.Drawing.Point(
        ($rect.Left + [int](($connW - $form.Width) / 2)),
        ($rect.Top + [int](($connH - $form.Height) / 2))
    )

    try {
        return $form.ShowDialog()
    } finally {
        $form.Dispose()
    }
}

function Show-TopMostYesNo($text, $title) {
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue

    # 2026-05-20 (v7.1.2): try the custom centered dialog first. If it
    # returns $null (Connector not running, or P/Invoke setup failed),
    # use the original screen-centered MessageBox so standalone
    # installer launches still produce a visible prompt.
    $result = Show-CenteredYesNo $text $title
    if ($null -ne $result) {
        return $result
    }

    return [System.Windows.Forms.MessageBox]::Show(
        $null,
        $text,
        $title,
        [System.Windows.Forms.MessageBoxButtons]::YesNo,
        [System.Windows.Forms.MessageBoxIcon]::Information,
        [System.Windows.Forms.MessageBoxDefaultButton]::Button1,
        [System.Windows.Forms.MessageBoxOptions]::DefaultDesktopOnly
    )
}

function Get-InstalledTerminalProcesses {
    $terminalPath = [IO.Path]::GetFullPath((Join-Path $installRoot 'terminal\TheConnector.Terminal.exe'))
    $queryErrors = @()
    $candidates = @(Get-Process -Name 'TheConnector.Terminal' -ErrorAction SilentlyContinue -ErrorVariable queryErrors)
    $matched = New-Object 'System.Collections.Generic.List[object]'
    $completed = $false
    try {
        foreach ($queryError in $queryErrors) {
            # Get-Process reports an ordinary absent name as a non-terminating error.
            # All other inventory errors leave ownership unknown and must abort.
            if ($queryError.FullyQualifiedErrorId -notmatch '^NoProcessFoundForGivenName(,|$)') {
                Write-Log 'ERROR: Cannot enumerate native terminal processes. Aborting update.'
                throw 'Could not verify native terminal process inventory.'
            }
        }
        foreach ($candidate in $candidates) {
            try {
                # Pin this process lifetime BEFORE reading its path. Kill/HasExited
                # then use this retained Process handle, never a later PID lookup.
                if ($candidate.Handle -eq [IntPtr]::Zero) { throw 'Process handle unavailable.' }
                if ($candidate.HasExited) { continue }
                $path = $candidate.Path
                if ([string]::IsNullOrWhiteSpace($path) -or $path -notmatch '^(?:[A-Za-z]:[\\/]|\\\\)') {
                    throw 'Process executable identity unavailable.'
                }
                $normalizedPath = [IO.Path]::GetFullPath($path)
                if ([StringComparer]::OrdinalIgnoreCase.Equals($normalizedPath, $terminalPath)) {
                    $matched.Add($candidate)
                }
            } catch {
                # Exit may race enumeration/path access. A confirmed exited object
                # is harmless; unreadable live identity is never safe to terminate.
                $exited = $false
                try { $exited = $candidate.HasExited } catch { }
                if ($exited) { continue }
                Write-Log "ERROR: Cannot verify native terminal PID $($candidate.Id). Aborting update."
                throw 'Could not verify native terminal executable identity.'
            }
        }
        $completed = $true
        return $matched.ToArray()
    } finally {
        foreach ($candidate in $candidates) {
            if (-not $completed -or -not $matched.Contains($candidate)) { $candidate.Dispose() }
        }
    }
}

function Stop-AppForUpdate {
    $terminalProcs = @(Get-InstalledTerminalProcesses)
    try {
    foreach ($terminal in $terminalProcs) {
        try {
            if (-not $terminal.HasExited) {
                $terminal.Kill()
                Write-Log "Force killed native terminal PID $($terminal.Id)."
            }
        } catch {
            Write-Log "Failed to kill native terminal PID $($terminal.Id): $_"
        }
    }
    # Stop any fzconnector.exe children FIRST, before killing the parent
    # TheConnector process. Pre-v6.5.0 fzconnector children were tied to
    # the parent via a Win32 Job Object so they died automatically when
    # TheConnector was killed, but the installer cannot rely on that
    # path: if Job Object setup failed during the parent's spawn (logged
    # as a warning, non-fatal — see IpcSession.SpawnFzConnector), the
    # fzconnector child can survive the parent's termination and hold a
    # file lock on the install-root binary that robocopy needs to
    # overwrite. Belt-and-suspenders: explicitly terminate any
    # fzconnector running from our install root before touching the
    # parent. Filtering by $_.Path under $installRoot avoids killing any
    # unrelated fzconnector instances the user might be running outside
    # The Connector.
    $fzProcs = @(Get-Process -Name 'fzconnector' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -like (Join-Path $installRoot '*') })
    foreach ($fz in $fzProcs) {
        try {
            Stop-Process -Id $fz.Id -Force
            Write-Log "Force killed fzconnector PID $($fz.Id)."
        } catch {
            Write-Log "Failed to kill fzconnector PID $($fz.Id): $_"
        }
    }

    # 500 ms grace period so any in-flight named-pipe write from the
    # parent completes (or fails closed) and pipe handles are released
    # before we kill the parent. Skipped entirely when no fzconnector
    # was running — no point sleeping for nothing.
    if ($fzProcs.Count -gt 0) {
        Start-Sleep -Milliseconds 500
    }

    $procs = @(Get-Process -Name 'TheConnector' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installedExe })
    if ($procs.Count -eq 0) {
        Write-Log "No TheConnector process found under install root."
    } else {
        foreach ($proc in $procs) {
            try {
                $proc | Stop-Process -Force
                Write-Log "Force killed PID $($proc.Id)."
            } catch {
                Write-Log "Failed to kill PID $($proc.Id): $_"
            }
        }
    }

    # Kill any FleetTracker.Applet sidecar started from our install root.
    # v6.9.0 added Fleet Tracker as a child sidecar of TheConnector. Force-
    # killing TheConnector skips its FormClosing path, so the sidecar's
    # WM_CLOSE never fires and the orphan keeps Fleet-Tracker\FleetTracker.Applet.exe
    # locked. Robocopy /MIR then fails Code 9 because it can't overwrite the
    # locked binary. Filter by $_.Path under $installRoot so we don't touch
    # unrelated FleetTracker.Applet processes.
    $ftProcs = @(Get-Process -Name 'FleetTracker.Applet' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -like (Join-Path $installRoot '*') })
    foreach ($ft in $ftProcs) {
        try {
            Stop-Process -Id $ft.Id -Force
            Write-Log "Force killed FleetTracker.Applet PID $($ft.Id)."
        } catch {
            Write-Log "Failed to kill FleetTracker.Applet PID $($ft.Id): $_"
        }
    }

    # Kill orphaned WebView2 browser processes spawned by the app.
    # These hold file locks that block robocopy even after the main app exits.
    $escapedRoot = [regex]::Escape($settingsRoot)
    $wv2Cim = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match $escapedRoot })
    foreach ($wv2 in $wv2Cim) {
        try {
            Stop-Process -Id $wv2.ProcessId -Force
            Write-Log "Killed WebView2 PID $($wv2.ProcessId)."
        } catch {
            Write-Log "Failed to kill WebView2 PID $($wv2.ProcessId): $_"
        }
    }

    # Verify all processes are gone (fact-based, no arbitrary delay)
    $timeout = 10
    $elapsed = 0
    while ($elapsed -lt $timeout) {
        $remaining = @(Get-Process -Name 'TheConnector' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installedExe })
        $remainingFz = @(Get-Process -Name 'fzconnector' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -like (Join-Path $installRoot '*') })
        $remainingFleet = @(Get-Process -Name 'FleetTracker.Applet' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -like (Join-Path $installRoot '*') })
        $remainingWv2 = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.CommandLine -match $escapedRoot })
        $queriedTerminals = @(Get-InstalledTerminalProcesses)
        try {
            $remainingTerminal = @($terminalProcs | Where-Object { -not $_.HasExited })
            $terminalRunning = $remainingTerminal.Count -gt 0 -or $queriedTerminals.Count -gt 0
        } finally {
            foreach ($terminal in $queriedTerminals) { $terminal.Dispose() }
        }
        if ($remaining.Count -eq 0 -and $remainingFz.Count -eq 0 -and
            $remainingFleet.Count -eq 0 -and $remainingWv2.Count -eq 0 -and -not $terminalRunning) {
            Write-Log "App, sidecars, and WebView2 confirmed stopped after ${elapsed}s."
            return
        }
        Start-Sleep -Seconds 1
        $elapsed++
    }

    Write-Log "ERROR: App or install-root child process still running after ${timeout}s. Aborting update."
    throw "Could not stop TheConnector application components."
    } finally {
        foreach ($terminal in $terminalProcs) { $terminal.Dispose() }
    }
}

function Get-VersionSafe([string]$path) {
    if (Test-Path $path) {
        try { return (Get-Item $path).VersionInfo.FileVersion } catch { return $null }
    }
    return $null
}

function Restore-InstalledExecutable {
    $copiedPayload = Join-Path $installRoot 'TheConnector.payload'
    if (-not [IO.File]::Exists($copiedPayload)) {
        throw "Copied application payload not found at $copiedPayload"
    }
    # Restore the runnable name only in this user's installation. The shared
    # distribution remains a payload; old direct-to-EXE shortcuts have no target.
    Move-Item -LiteralPath $copiedPayload -Destination $installedExe -Force
}

function Test-LegacyCleanupRequired([string]$installedVersion) {
    if (-not (Test-Path -LiteralPath $installedExe -PathType Leaf)) {
        Write-Log "Installed exe missing: preserving settings for install or repair."
        return $false
    }

    $parsed = $null
    if (-not [Version]::TryParse($installedVersion, [ref]$parsed)) {
        Write-Log "Installed version unreadable ($installedVersion): preserving settings for repair."
        return $false
    }

    if ($parsed -lt $legacyCleanupThreshold) {
        Write-Log "Legacy cleanup required: installed version $parsed is below $legacyCleanupThreshold."
        return $true
    }

    Write-Log "Legacy cleanup not required: installed version $parsed is at or above $legacyCleanupThreshold."
    return $false
}

function Clear-DirectoryContentsExcept([string]$root, [string[]]$preservePaths) {
    if (-not (Test-Path -LiteralPath $root -PathType Container)) { return }

    $preserveFullPaths = @($preservePaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object {
        try { [System.IO.Path]::GetFullPath($_) } catch { $_ }
    })

    foreach ($item in @(Get-ChildItem -LiteralPath $root -Force -ErrorAction SilentlyContinue)) {
        $itemFullPath = try { [System.IO.Path]::GetFullPath($item.FullName) } catch { $item.FullName }
        $preserve = $false
        foreach ($preservePath in $preserveFullPaths) {
            if ([string]::Equals($itemFullPath, $preservePath, [System.StringComparison]::OrdinalIgnoreCase)) {
                $preserve = $true
                break
            }
        }

        if ($preserve) {
            Write-Log "Preserving $($item.FullName) during legacy cleanup."
            continue
        }

        try {
            Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
            Write-Log "Removed legacy item $($item.FullName)."
        } catch {
            Write-Log "Failed to remove legacy item $($item.FullName): $_"
            throw
        }
    }
}

function Clear-LegacyConnectorState {
    Write-Log "Starting legacy app-data cleanup for v$installerVersion."

    Clear-DirectoryContentsExcept -root $settingsRoot -preservePaths @(
        $lockFilePath, (Join-Path $settingsRoot 'Terminal'),
        $fzConnectorSettingsRoot, (Join-Path $settingsRoot 'defaults-state.json'))

    if (Test-Path -LiteralPath $legacySettingsRoot -PathType Container) {
        try {
            Remove-Item -LiteralPath $legacySettingsRoot -Recurse -Force -ErrorAction Stop
            Write-Log "Removed legacy roaming settings root $legacySettingsRoot."
        } catch {
            Write-Log "Failed to remove legacy roaming settings root $legacySettingsRoot`: $_"
            throw
        }
    }

    Write-Log "Legacy app-data cleanup complete."
}

function Get-FirstExistingFile([string[]]$paths) {
    foreach ($path in $paths) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { return $path }
    }
    return $null
}

function Write-DefaultFile([string]$path, [string]$text, [byte[]]$bytes = $null) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $temporary = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        if ($null -eq $bytes) { $bytes = (New-Object Text.UTF8Encoding($false, $true)).GetBytes($text) }
        $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($temporary, $path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $path) }
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}

function Read-DefaultsJson([string]$path) {
    Add-Type -AssemblyName System.Runtime.Serialization
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -eq 0 -or $bytes.Length -gt 4MB) { throw 'Defaults JSON size is invalid.' }
    $text = (New-Object Text.UTF8Encoding($false, $true)).GetString($bytes).TrimStart([char]0xFEFF)
    # ConvertFrom-Json silently accepts duplicate keys in Windows PowerShell.
    # The framework JSON reader exposes each property, including duplicates.
    $jsonBytes = [Text.Encoding]::UTF8.GetBytes($text)
    $reader = [Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader($jsonBytes, [Xml.XmlDictionaryReaderQuotas]::Max)
    $document = New-Object Xml.XmlDocument
    try { $document.Load($reader) } finally { $reader.Dispose() }
    foreach ($object in $document.SelectNodes('//*[@type="object"]')) {
        $keys = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        foreach ($property in $object.ChildNodes) {
            $key = $property.LocalName + ':' + $property.GetAttribute('item')
            if (-not $keys.Add($key)) { throw 'Defaults JSON contains duplicate properties.' }
        }
    }
    $value = $text | ConvertFrom-Json
    # Preserve all 64 revision bits; ConvertFrom-Json 5.1 otherwise uses Double
    # for values above Int64.MaxValue.
    $revision = $document.SelectSingleNode('/root/revision')
    if ($null -ne $revision) {
        $parsed = [uint64]0
        if ($revision.GetAttribute('type') -ne 'number' -or -not [uint64]::TryParse($revision.InnerText, [ref]$parsed)) { throw 'Invalid library revision.' }
        $value.revision = $parsed
    }
    return $value
}

function Assert-DefaultsFields($value, [string[]]$fields) {
    if ($null -eq $value -or $value -isnot [pscustomobject]) { throw 'Expected a JSON object.' }
    $names = @($value.PSObject.Properties.Name)
    if ($names.Count -ne $fields.Count) { throw 'Unexpected JSON fields.' }
    foreach ($field in $fields) { if ($names -cnotcontains $field) { throw "Missing JSON field $field." } }
}

function Assert-DefaultsText($value, [int]$maximum) {
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value -match '[\x00-\x1f\x7f-\x9f\u2028\u2029]' -or
        (New-Object Text.UTF8Encoding($false, $true)).GetByteCount($value) -gt $maximum) { throw 'Invalid default item text.' }
}

function Assert-SavedCommandLibrary($library) {
    Assert-DefaultsFields $library @('schemaVersion','revision','visible','width','groups','ungrouped')
    if (($library.schemaVersion -isnot [int] -and $library.schemaVersion -isnot [long]) -or $library.schemaVersion -ne 1 -or $library.revision -isnot [uint64] -or
        $library.visible -isnot [bool] -or $library.width -is [string] -or $library.width -is [bool] -or
        $null -eq $library.width -or [double]::IsNaN([double]$library.width) -or $library.width -lt 220 -or $library.width -gt 600 -or
        $library.groups -isnot [array] -or $library.ungrouped -isnot [array] -or $library.groups.Count -gt 256) { throw 'Invalid saved-command library state.' }
    $identifiers = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $commands = @($library.ungrouped)
    foreach ($group in $library.groups) {
        Assert-DefaultsFields $group @('id','name','expanded','commands')
        Assert-DefaultsText $group.id 128; Assert-DefaultsText $group.name 512
        if (-not $identifiers.Add($group.id) -or $group.expanded -isnot [bool] -or $group.commands -isnot [array]) { throw 'Invalid saved-command folder.' }
        $commands += @($group.commands)
    }
    if ($commands.Count -gt 4096) { throw 'Saved-command limit exceeded.' }
    foreach ($command in $commands) {
        Assert-DefaultsFields $command @('id','name','text')
        Assert-DefaultsText $command.id 128; Assert-DefaultsText $command.name 512; Assert-DefaultsText $command.text 32768
        if (-not $identifiers.Add($command.id)) { throw 'Duplicate saved-command ID.' }
    }
}

function Read-DefaultsState([string]$path) {
    if (-not [IO.File]::Exists($path)) {
        return [pscustomobject]@{schemaVersion=1;shellIds=@();fzInitialized=$false;fzBookmarks=@();fzSettings=@()}
    }
    $state = Read-DefaultsJson $path
    Assert-DefaultsFields $state @('schemaVersion','shellIds','fzInitialized','fzBookmarks','fzSettings')
    if (($state.schemaVersion -isnot [int] -and $state.schemaVersion -isnot [long]) -or $state.schemaVersion -ne 1 -or $state.fzInitialized -isnot [bool]) { throw 'Invalid defaults state version.' }
    foreach ($name in @('shellIds','fzBookmarks','fzSettings')) {
        if ($state.$name -isnot [array]) { throw 'Invalid defaults state list.' }
        $seen = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        foreach ($id in $state.$name) {
            Assert-DefaultsText $id 65536
            if (-not $seen.Add($id)) { throw 'Duplicate defaults state identity.' }
        }
    }
    return $state
}

function Apply-AppDefaultJson {
    $appDefaultsRoot = if (Test-Path -LiteralPath $defaultsAppRoot -PathType Container) { $defaultsAppRoot } else { $defaultsRoot }
    $jsonDefaults = @(Get-ChildItem -LiteralPath $appDefaultsRoot -Filter '*.json' -File -ErrorAction SilentlyContinue)
    if ($jsonDefaults.Count -eq 0) {
        Write-Log "No app JSON defaults found at $appDefaultsRoot."
        return
    }

    try {
        Write-Log "Seeding missing app config from $appDefaultsRoot (*.json)."
        foreach ($jsonDefault in $jsonDefaults) {
            if ($jsonDefault.Name -in @('saved-commands.json','defaults-state.json')) { continue }
            $target = Join-Path $settingsRoot $jsonDefault.Name
            if (-not [IO.File]::Exists($target)) {
                $null = Read-DefaultsJson $jsonDefault.FullName
                Write-DefaultFile $target ([IO.File]::ReadAllText($jsonDefault.FullName))
            }
        }
        Write-Log "App default config applied."
    } catch {
        Write-Log "Failed to apply app default config: $_"
    }
}

function Apply-TerminalDefaults($state) {
    $source = Join-Path $defaultsRoot 'terminal/saved-commands.json'
    if (-not [IO.File]::Exists($source)) { return }
    $defaults = Read-DefaultsJson $source; Assert-SavedCommandLibrary $defaults
    $target = Join-Path $settingsRoot 'Terminal/saved-commands.json'
    $exists = [IO.File]::Exists($target)
    $library = if ($exists) { Read-DefaultsJson $target } else {
        [pscustomobject]@{schemaVersion=1;revision=[uint64]0;visible=$true;width=300;groups=@();ungrouped=@()}
    }
    Assert-SavedCommandLibrary $library
    $seen = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($id in $state.shellIds) { [void]$seen.Add($id) }
    $present = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($group in $library.groups) {
        [void]$present.Add($group.id)
        foreach ($command in $group.commands) { [void]$present.Add($command.id) }
    }
    foreach ($command in $library.ungrouped) { [void]$present.Add($command.id) }
    $changed = $false
    # Root defaults precede new folder contents redirected from a deleted folder.
    $sources = @([pscustomobject]@{id='';commands=$defaults.ungrouped}) + @($defaults.groups)
    foreach ($sourceGroup in $sources) {
        $destination = $null
        if ($sourceGroup.id) {
            $destination = @($library.groups | Where-Object { $_.id -ceq $sourceGroup.id }) | Select-Object -First 1
            if ($null -eq $destination -and -not $seen.Contains($sourceGroup.id) -and -not $present.Contains($sourceGroup.id)) {
                $destination = [pscustomobject]@{id=$sourceGroup.id;name=$sourceGroup.name;expanded=$sourceGroup.expanded;commands=@()}
                $library.groups += @($destination); [void]$present.Add($sourceGroup.id); $changed=$true
            }
            [void]$seen.Add($sourceGroup.id)
        }
        foreach ($command in $sourceGroup.commands) {
            if (-not $seen.Contains($command.id) -and -not $present.Contains($command.id)) {
                if ($null -eq $destination) { $library.ungrouped += @($command) }
                else { $destination.commands += @($command) }
                [void]$present.Add($command.id); $changed=$true
            }
            [void]$seen.Add($command.id)
        }
    }
    if ($changed -or -not $exists) {
        if ($library.revision -eq [uint64]::MaxValue) { throw 'Library revision exhausted.' }
        if ($changed) { $library.revision = [uint64]($library.revision + [uint64]1) }
        Assert-SavedCommandLibrary $library
        $text = $library | ConvertTo-Json -Depth 10
        if ([Text.Encoding]::UTF8.GetByteCount($text) -gt 4MB) { throw 'Saved-command library is too large.' }
        Write-DefaultFile $target $text
    }
    $state.shellIds = @($seen | Sort-Object -CaseSensitive)
}

function Read-FzDefaultsXml([string]$path) {
    if ((Get-Item -LiteralPath $path).Length -gt 4MB) { throw 'FileZilla settings are too large.' }
    $options = New-Object Xml.XmlReaderSettings
    $options.DtdProcessing = [Xml.DtdProcessing]::Prohibit; $options.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create($path, $options)
    $document = New-Object Xml.XmlDocument; $document.PreserveWhitespace=$true; $document.XmlResolver=$null
    try { $document.Load($reader) } finally { $reader.Dispose() }
    if ($document.DocumentElement.Name -ne 'FZConnector6' -or $document.SelectNodes('/FZConnector6/Settings').Count -ne 1) { throw 'Invalid FileZilla settings schema.' }
    $keys = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($setting in $document.SelectNodes('/FZConnector6/Settings/Setting')) {
        $key = $setting.GetAttribute('name') + '|' + $setting.GetAttribute('platform')
        if (-not $setting.HasAttribute('name') -or -not $keys.Add($key)) { throw 'Invalid or duplicate FileZilla setting.' }
        if ($setting.GetAttribute('name') -in @('Local bookmarks','Remote bookmarks')) {
            if ($setting.SelectNodes('Bookmarks').Count -ne 1) { throw 'Invalid FileZilla bookmark container.' }
            $paths = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
            foreach ($bookmark in $setting.SelectNodes('Bookmarks/B')) {
                Assert-DefaultsText $bookmark.GetAttribute('name') 32768
                Assert-DefaultsText $bookmark.GetAttribute('path') 32768
                if (-not $paths.Add($bookmark.GetAttribute('path'))) { throw 'Duplicate FileZilla bookmark path.' }
            }
        }
    }
    return ,$document
}

function Apply-FzConnectorDefault($state) {
    $sourceFzConnectorConfig = Get-FirstExistingFile @(
        (Join-Path $defaultsFzcRoot 'fzconnector.xml'),
        (Join-Path $defaultsRoot 'fzconnector.xml')
    )

    if (-not $sourceFzConnectorConfig) {
        Write-Log "No FZConnector default config found."
        return
    }

    $defaults = Read-FzDefaultsXml $sourceFzConnectorConfig
    $exists = [IO.File]::Exists($fzConnectorConfigPath)
    $document = if ($exists) { Read-FzDefaultsXml $fzConnectorConfigPath } else {
        $empty = New-Object Xml.XmlDocument
        [void]$empty.AppendChild($empty.ImportNode($defaults.DocumentElement, $false))
        [void]$empty.DocumentElement.AppendChild($empty.CreateElement('Settings'))
        $empty
    }
    $seenBookmarks = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $seenSettings = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($id in $state.fzBookmarks) { [void]$seenBookmarks.Add($id) }
    foreach ($id in $state.fzSettings) { [void]$seenSettings.Add($id) }
    $changed = -not $exists
    foreach ($sourceSetting in $defaults.SelectNodes('/FZConnector6/Settings/Setting')) {
        $name=$sourceSetting.GetAttribute('name'); $platform=$sourceSetting.GetAttribute('platform')
        $key=$name + '|' + $platform
        $targetSetting = @($document.SelectNodes('/FZConnector6/Settings/Setting') | Where-Object { $_.GetAttribute('name') -ceq $name -and $_.GetAttribute('platform') -ceq $platform }) | Select-Object -First 1
        if ($name -in @('Local bookmarks','Remote bookmarks')) {
            foreach ($bookmark in $sourceSetting.SelectNodes('Bookmarks/B')) {
                $identity = $name + '|' + $bookmark.GetAttribute('path')
                if ($seenBookmarks.Contains($identity)) { continue }
                # Existing FZ profiles predate this ledger: baseline all shipped
                # bookmarks, since missing/changed ones may be intentional edits.
                if ($exists -and -not $state.fzInitialized) { [void]$seenBookmarks.Add($identity); continue }
                $present = $null
                if ($null -ne $targetSetting) { $present = @($targetSetting.SelectNodes('Bookmarks/B') | Where-Object { $_.GetAttribute('path') -ceq $bookmark.GetAttribute('path') }) | Select-Object -First 1 }
                if ($null -eq $present) {
                    if ($null -ne $targetSetting -and $targetSetting.SelectNodes('Bookmarks/B').Count -ge 100) { continue }
                    if ($null -eq $targetSetting) {
                        $targetSetting = $document.ImportNode($sourceSetting, $false)
                        [void]$targetSetting.AppendChild($document.CreateElement('Bookmarks'))
                        [void]$document.SelectSingleNode('/FZConnector6/Settings').AppendChild($targetSetting)
                    }
                    [void]$targetSetting.SelectSingleNode('Bookmarks').AppendChild($document.ImportNode($bookmark, $true)); $changed=$true
                }
                [void]$seenBookmarks.Add($identity)
            }
        } else {
            if ($null -eq $targetSetting -and -not $seenSettings.Contains($key)) {
                [void]$document.SelectSingleNode('/FZConnector6/Settings').AppendChild($document.ImportNode($sourceSetting, $true)); $changed=$true
            }
        }
        [void]$seenSettings.Add($key)
    }
    if ($changed) { Write-DefaultFile $fzConnectorConfigPath $document.OuterXml }
    $state.fzInitialized=$true
    $state.fzBookmarks=@($seenBookmarks | Sort-Object -CaseSensitive)
    $state.fzSettings=@($seenSettings | Sort-Object -CaseSensitive)
}

function Apply-DefaultFiles {
    if (-not (Test-Path -LiteralPath $defaultsRoot -PathType Container)) {
        Write-Log "Defaults folder not found at $defaultsRoot (skipping default config copy)."
        return
    }

    $statePath = Join-Path $settingsRoot 'defaults-state.json'
    try { $state=Read-DefaultsState $statePath }
    catch { Write-Log "Defaults state invalid; leaving existing defaults and settings unchanged: $_"; return }
    # Targets and ledger are separate files. Keep the original bytes while the
    # app is stopped so a failed ledger commit cannot expose untracked defaults.
    $originals = @()
    try {
        foreach ($path in @((Join-Path $settingsRoot 'Terminal/saved-commands.json'), $fzConnectorConfigPath)) {
            $existed = [IO.File]::Exists($path)
            $bytes = if ($existed) { ,([IO.File]::ReadAllBytes($path)) } else { $null }
            $originals += [pscustomobject]@{path=$path;existed=$existed;bytes=$bytes}
        }
    } catch { Write-Log "Cannot retain original settings; skipping defaults: $_"; return }
    $before=$state | ConvertTo-Json -Depth 10
    Apply-AppDefaultJson
    try { Apply-TerminalDefaults $state } catch { Write-Log "Terminal defaults left unchanged: $_" }
    try { Apply-FzConnectorDefault $state } catch { Write-Log "FileZilla defaults left unchanged: $_" }
    $after=$state | ConvertTo-Json -Depth 10
    if ($before -cne $after) {
        try { Write-DefaultFile $statePath $after }
        catch {
            Write-Log "Could not record applied defaults; restoring previous command and FileZilla libraries: $_"
            foreach ($original in $originals) {
                $currentExists = [IO.File]::Exists($original.path)
                if ($original.existed) {
                    if (-not $currentExists -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($original.path)) -cne [Convert]::ToBase64String($original.bytes)) {
                        Write-DefaultFile -path $original.path -bytes $original.bytes
                    }
                } elseif ($currentExists) {
                    $root = [IO.Path]::GetFullPath($settingsRoot).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
                    $target = [IO.Path]::GetFullPath($original.path)
                    if (-not $target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw 'Defaults rollback target escaped the settings directory.' }
                    [IO.File]::Delete($target)
                }
            }
        }
    }
}

function Update-Paths-Sticky {
    Write-Log "Checking paths.json..."
    Ensure-Paths-Migrated

    # Load existing if available
    $config = @{ CsvPath = $null; InstallerPath = $null; FtpLocalPath = $null; CcsFtpLocalPath = $null }
    $dirty = $false
    if (Test-Path $pathsPath) {
        try {
            $raw = Get-Content $pathsPath -Raw
            $loaded = $raw | ConvertFrom-Json
            $config.CsvPath = $loaded.CsvPath
            $config.InstallerPath = $loaded.InstallerPath
            $config.FtpLocalPath = $loaded.FtpLocalPath
            $config.CcsFtpLocalPath = $loaded.CcsFtpLocalPath
        } catch {
            Write-Log "Error parsing paths.json. Will reset."
            $config = @{ CsvPath = $null; InstallerPath = $null; FtpLocalPath = $null; CcsFtpLocalPath = $null }
            $dirty = $true
        }
    }

    # CSV
    $csvValid = (-not [string]::IsNullOrWhiteSpace($config.CsvPath)) -and (Test-Path $config.CsvPath)
    if (-not $csvValid) {
        if (Test-Path $sourceReportsCsv) {
            Write-Log "CSV path invalid ($($config.CsvPath)). Resetting to source: $sourceReportsCsv"
            $config.CsvPath = $sourceReportsCsv
            $dirty = $true
        } else {
            Write-Log "CSV not found at $sourceReportsCsv"
        }
    } else {
        Write-Log "CSV path valid. Keeping: $($config.CsvPath)"
    }

    # v7.9.2: the app derives copy_station_info.csv as the SIBLING of CsvPath.
    # Nothing is written to paths.json for it; we only report whether the
    # sibling exists so a missing Copy inventory is visible in installer.log.
    if (-not [string]::IsNullOrWhiteSpace($config.CsvPath)) {
        $copyCsvExpected = Join-Path (Split-Path -Parent $config.CsvPath) 'copy_station_info.csv'
        if (Test-Path -LiteralPath $copyCsvExpected -PathType Leaf) {
            Write-Log "Copy station report found: $copyCsvExpected"
        } elseif (Test-Path -LiteralPath $sourceCopyCsv -PathType Leaf) {
            Write-Log "Copy station report missing beside $($config.CsvPath); stage $sourceCopyCsv next to the aircraft report."
        } else {
            Write-Log "Copy station report not found beside the aircraft report or in installer source; Copy tab will show 'report unavailable'."
        }
    }

    # Installer path — anchor used by the app's UpdateChecker to locate the
    # network share for auto-updates. Reset to the currently-running installer
    # whenever it's missing or points at something that no longer exists.
    $installerValid = (-not [string]::IsNullOrWhiteSpace($config.InstallerPath)) -and (Test-Path $config.InstallerPath)
    if (-not $installerValid) {
        Write-Log "Installer path invalid ($($config.InstallerPath)). Resetting to source: $installerPath"
        $config.InstallerPath = $installerPath
        $dirty = $true
    } else {
        Write-Log "Installer path valid. Keeping: $($config.InstallerPath)"
    }

    # FtpLocalPath and CcsFtpLocalPath are user-chosen folders — preserve unconditionally.

    if ($dirty -or (-not (Test-Path $pathsPath))) {
        $config | ConvertTo-Json -Depth 2 | Set-Content -Path $pathsPath -Encoding UTF8
        Write-Log "paths.json written."
    } else {
        Write-Log "paths.json unchanged."
    }
}

function Ensure-Paths-Migrated {
    if (-not (Test-Path $pathsPath) -and (Test-Path $legacyPathsPath)) {
        try {
            Write-Log "Migrating legacy paths.json from Roaming to LocalAppData."
            $targetDir = Split-Path -Parent $pathsPath
            if (-not (Test-Path $targetDir)) { New-Item -ItemType Directory -Path $targetDir -Force | Out-Null }
            Copy-Item -Path $legacyPathsPath -Destination $pathsPath -Force
        } catch {
            Write-Log "Failed to migrate legacy paths.json: $_"
        }
    }
}

# --- 3. EXECUTION FLOW ---

Write-Log "--- Installer Started (v$installerVersion) ---"

if (-not (Test-Path $payloadExe)) {
    Write-Log "Payload exe not found at $payloadExe"
    throw "Payload exe not found at $payloadExe"
}

# Step 1: Is app running?
$isRunning = $false
if ($update) {
    Write-Log "Step 1: App-triggered update. Skipping focus."
} else {
    $runningProc = Get-Process -Name 'TheConnector' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installedExe }
    $isRunning = ($null -ne $runningProc)

    if ($isRunning) {
        Write-Log "Step 1: App is running. Launching executable to focus window."
        if (Test-Path $installedExe) {
            Start-Process -FilePath $installedExe -WorkingDirectory $installRoot
        }
    } else {
        Write-Log "Step 1: App is NOT running."
    }
}

# Step 2: Version check
$vSource = Get-VersionSafe $payloadExe
if (-not $vSource) {
    Write-Log "Failed to read source version."
    throw "Missing source version."
}
$vInstalled = Get-VersionSafe $installedExe

# Re-check running state (may have changed since Step 1)
$runningProc = Get-Process -Name 'TheConnector' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $installedExe }
$isRunning = ($null -ne $runningProc)

if (Test-LegacyCleanupRequired $vInstalled) {
    Write-Log "Step 2: Running legacy cleanup before install/update."
    Show-ProgressUi 'Preparing install...'
    Set-ProgressStatus 'Stopping The Connector...'
    Stop-AppForUpdate
    Set-ProgressStatus 'Cleaning up older installation...'
    Clear-LegacyConnectorState
    $vInstalled = $null
    $isRunning = $false
}

# Use [Version] for proper semantic comparison — prevents silent downgrades.
# String equality would treat ANY difference as "update needed", including
# running an older installer against a newer installation.
$verInstalled = $null; $verSource = $null
$canCompare = [Version]::TryParse($vInstalled, [ref]$verInstalled) -and [Version]::TryParse($vSource, [ref]$verSource)

if (($canCompare -and $verInstalled -ge $verSource) -or (-not $canCompare -and $vInstalled -eq $vSource)) {
    Write-Log "Step 2: Version Current ($vInstalled)."
    Update-Paths-Sticky
    if ($update) {
        Write-Log "App-triggered but no update needed. Exiting."
        exit
    }
    if (-not $isRunning) {
        Write-Log "Launching..."
        Start-Process -FilePath $installedExe -WorkingDirectory $installRoot
    }
    Write-Log "Exiting (Up to date)."
    exit
} else {
    Write-Log "Step 2: Update Needed ($vInstalled -> $vSource)."
    if ($isRunning) {
        # YesNo prompt happens BEFORE the progress dialog so we never stack
        # two topmost windows. If the user declines, no progress UI is shown.
        $result = Show-TopMostYesNo "An update is available ($vInstalled -> $vSource). Update now?" "Update Available"
        if ($result -ne [System.Windows.Forms.DialogResult]::Yes) {
            Write-Log "User declined update."
            Update-Paths-Sticky
            exit
        }
        Write-Log "User accepted update. Stopping app..."
        Show-ProgressUi 'Preparing update...'
        Set-ProgressStatus 'Stopping The Connector...'
        Stop-AppForUpdate
    } else {
        # No prompt needed: show progress UI immediately so the user sees
        # something the moment work begins.
        Show-ProgressUi 'Preparing update...'
        # The main app may have already exited after launching an app-triggered
        # update while a legacy Fleet/FZ child is still unwinding. Reuse the
        # existing install-root-scoped cleanup before /MIR so obsolete locked
        # topology cannot survive an otherwise successful version update.
        Write-Log "App is not running. Checking for install-root child processes before copy..."
        Stop-AppForUpdate
    }

    # App is now not running -- proceed with update
    Set-ProgressStatus 'Copying application files...'
    Write-Log "Starting Robocopy..."
    if (-not (Test-Path $installRoot)) { New-Item -ItemType Directory -Path $installRoot -Force | Out-Null }
    $exitCode = Invoke-RobocopyWithProgress -source $sourceAppRoot -target $installRoot
    if ($exitCode -ge 8) {
        Write-Log "Robocopy Failed (Code $exitCode)"
        throw "Update failed."
    }
    Write-Log "Robocopy Complete (Code $exitCode)."

    Restore-InstalledExecutable

    Set-ProgressStatus 'Verifying update...'
    # Verify the copied exe has a valid Authenticode signature before launching.
    # Prevents a tampered payload beside a still-signed installer from executing.
    $copiedExeSig = Get-AuthenticodeSignature -FilePath $installedExe -ErrorAction SilentlyContinue
    if ($copiedExeSig.Status -ne 'Valid') {
        Write-Log "SECURITY: Copied TheConnector.exe is not validly signed (status: $($copiedExeSig.Status)). Aborting launch."
        throw "Update payload signature verification failed. The copied executable is not signed."
    }

    # 2026-06-02: also pin the SIGNER, not just validity. Status -eq 'Valid' only
    # proves the payload chains to a trusted CA -- any validly-signed exe would
    # pass. Compare the payload signer subject to THIS installer's own signer
    # (both are the Organization EV cert) so a differently-signed payload is
    # rejected even if its chain is independently valid. If the installer itself
    # is unsigned (a local .ps1/dev run) we can't pin -- fall back to the
    # validity-only check above. Production installers are always signed, and the
    # app refuses to launch an unsigned installer in the first place.
    $installerSig = Get-AuthenticodeSignature -FilePath $installerPath -ErrorAction SilentlyContinue
    if ($installerSig -and $installerSig.Status -eq 'Valid' -and $installerSig.SignerCertificate) {
        $expectedSubject = $installerSig.SignerCertificate.Subject
        $copiedSubject = if ($copiedExeSig.SignerCertificate) { $copiedExeSig.SignerCertificate.Subject } else { '<none>' }
        if ($copiedSubject -ne $expectedSubject) {
            Write-Log "SECURITY: Copied TheConnector.exe signer mismatch (expected: $expectedSubject, got: $copiedSubject). Aborting launch."
            throw "Update payload signer verification failed. The copied executable is not signed by the expected publisher."
        }
        Write-Log "Payload signature + signer verified ($expectedSubject)."
    } else {
        Write-Log "Payload signature verified (signer pin skipped: installer not signed)."
    }

    Set-ProgressStatus 'Applying defaults...'
    Apply-DefaultFiles
}

# Step 3: Paths check (always run)
if ($script:progressUiReady) { Set-ProgressStatus 'Saving paths...' }
Update-Paths-Sticky

# Launch new version
if ($script:progressUiReady) { Set-ProgressStatus 'Launching The Connector...' }
Write-Log "Launching new version..."
Start-Process -FilePath $installedExe -WorkingDirectory $installRoot

Write-Log "Installer finished."

} finally {
    # Tear down the progress dialog first so any thrown error message that
    # follows is not hidden behind a topmost form. Close-ProgressUi is
    # best-effort and never throws. The outer try opens before the helper
    # function definitions execute, so pre-helper errors (log rotation,
    # path resolution) could otherwise throw "command not found" here and
    # mask the real installer error -- guard with Get-Command.
    if (Get-Command Close-ProgressUi -ErrorAction SilentlyContinue) { Close-ProgressUi }
    if ($script:lockFile) { $script:lockFile.Close() }
}
