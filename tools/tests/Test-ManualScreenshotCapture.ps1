[CmdletBinding()]
param()
# Contract test for the image half of tools/New-ManualScreenshots.ps1: stitching
# window images onto one transparent canvas, and the Windows 11 corner radius.
# Pure bitmaps only, so it runs without The Connector or any window on screen.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\ManualScreenshotCapture.ps1')
Add-Type -AssemblyName System.Drawing

function New-SolidBitmap([int]$Width, [int]$Height, [System.Drawing.Color]$Color) {
    $bitmap = [System.Drawing.Bitmap]::new($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.Clear($Color)
    $graphics.Dispose()
    return $bitmap
}

function Assert-Pixel($Bitmap, [int]$X, [int]$Y, [int]$Alpha, [string]$Rgb, [string]$Why) {
    $pixel = $Bitmap.GetPixel($X, $Y)
    if ($pixel.A -ne $Alpha) { throw "FAIL ($Why): pixel $X,$Y alpha $($pixel.A), expected $Alpha" }
    if ($Rgb -and ('{0},{1},{2}' -f $pixel.R, $pixel.G, $pixel.B) -ne $Rgb) {
        throw "FAIL ($Why): pixel $X,$Y colour $($pixel.R),$($pixel.G),$($pixel.B), expected $Rgb"
    }
}

# Main window 100x60 at (10,20) with Windows 11 corners, a square 12x30 side
# tab at (115,25), and a 40x20 dialog at (30,30) painted last so it sits on top.
$main = New-SolidBitmap 100 60 ([System.Drawing.Color]::FromArgb(255, 200, 0, 0))
$tab = New-SolidBitmap 12 30 ([System.Drawing.Color]::FromArgb(255, 0, 0, 200))
$dialog = New-SolidBitmap 40 20 ([System.Drawing.Color]::FromArgb(255, 0, 150, 0))
$layers = @(
    [pscustomobject]@{ Image = $main; Left = 10; Top = 20; Radius = 8 }
    [pscustomobject]@{ Image = $tab; Left = 115; Top = 25; Radius = 0 }
    [pscustomobject]@{ Image = $dialog; Left = 30; Top = 30; Radius = 0 }
)
$canvas = Merge-WindowLayers -Layers $layers
try {
    if ($canvas.Width -ne 117 -or $canvas.Height -ne 60) { throw "FAIL: canvas $($canvas.Width)x$($canvas.Height), expected 117x60 (union of the windows)" }
    if ($canvas.PixelFormat -ne [System.Drawing.Imaging.PixelFormat]::Format32bppArgb) { throw "FAIL: canvas is $($canvas.PixelFormat), expected 32bpp ARGB" }
    Assert-Pixel $canvas 0 0 0 $null 'rounded main-window corner is cut away'
    Assert-Pixel $canvas 99 59 0 $null 'rounded bottom-right corner is cut away'
    Assert-Pixel $canvas 50 45 255 '200,0,0' 'main window body is opaque'
    Assert-Pixel $canvas 0 30 255 '200,0,0' 'main window edge away from corners stays opaque'
    Assert-Pixel $canvas 102 30 0 $null 'gap between main window and side tab is transparent'
    Assert-Pixel $canvas 110 2 0 $null 'area above the side tab is transparent'
    Assert-Pixel $canvas 105 5 255 '0,0,200' 'square side tab keeps its corner'
    Assert-Pixel $canvas 25 15 255 '0,150,0' 'later layer paints over an earlier one'
}
finally {
    $canvas.Dispose(); $main.Dispose(); $tab.Dispose(); $dialog.Dispose()
}

# Corner radius follows DWM: 8 px round, 4 px small, none when opted out, and a
# default window only rounds when it has a frame. Scales with monitor DPI.
$cases = @(
    @{ Preference = 2; HasFrame = $false; Dpi = 96; Expected = 8 }
    @{ Preference = 3; HasFrame = $true; Dpi = 96; Expected = 4 }
    @{ Preference = 1; HasFrame = $true; Dpi = 96; Expected = 0 }
    @{ Preference = 0; HasFrame = $true; Dpi = 144; Expected = 12 }
    @{ Preference = 0; HasFrame = $false; Dpi = 144; Expected = 0 }
)
foreach ($case in $cases) {
    $actual = Get-CornerRadius -CornerPreference $case.Preference -HasFrame $case.HasFrame -Dpi $case.Dpi
    if ($actual -ne $case.Expected) {
        throw "FAIL: corner radius for preference $($case.Preference), frame $($case.HasFrame), $($case.Dpi) dpi was $actual, expected $($case.Expected)"
    }
}

Write-Host 'PASS: Test-ManualScreenshotCapture'
