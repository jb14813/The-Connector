[CmdletBinding()]
param([switch]$LegacyOmissionBaseline)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$verifier = Join-Path $projectRoot 'tools/Test-LicenseBundle.ps1'
$fixtureRoot = Join-Path $projectRoot ('artifacts/license-bundle-tests/' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $fixtureRoot
$failures = [Collections.Generic.List[string]]::new()
$passed = 0
$newFiles = @('terminal/Microsoft-UI-Xaml-2.8.4-LICENSE.txt', 'terminal/Microsoft-ThemeHelpers-0.8.250811004-STATUS.txt', 'installer/PS2EXE-1.0.18-NOTICE.txt')

function New-Fixture([string]$name) {
    $root = Join-Path $fixtureRoot $name
    $null = New-Item -ItemType Directory -Path (Join-Path $root 'TheConnectorApp')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'TheConnectorApp/Licenses') -Destination (Join-Path $root 'TheConnectorApp/Licenses') -Recurse
    Copy-Item -LiteralPath (Join-Path $projectRoot 'TheConnectorApp/TheConnectorApp.csproj') -Destination (Join-Path $root 'TheConnectorApp/TheConnectorApp.csproj')
    Copy-Item -LiteralPath (Join-Path $projectRoot '.gitattributes') -Destination (Join-Path $root '.gitattributes')
    if ($LegacyOmissionBaseline) {
        # Isolate the NEW omission contract from the known pre-existing source
        # release mismatch. Only this copied fixture project is aligned.
        $manifest = Get-Content (Join-Path $root 'TheConnectorApp/Licenses/manifest.json') -Raw | ConvertFrom-Json
        [xml]$project = Get-Content (Join-Path $root 'TheConnectorApp/TheConnectorApp.csproj') -Raw
        $project.SelectSingleNode('//PropertyGroup/Version').InnerText = $manifest.releaseVersion
        $project.Save((Join-Path $root 'TheConnectorApp/TheConnectorApp.csproj'))
    }
    $root
}
function Save-Manifest([string]$root, $manifest) {
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'TheConnectorApp/Licenses/manifest.json') -Encoding utf8NoBOM
}
function Check([string]$name, [string]$root, [bool]$success, [string]$diagnostic = '', [string]$publish = '') {
    $arguments = @('-NoProfile','-File',$verifier,'-ProjectRoot',$root)
    if ($publish) { $arguments += @('-PublishPath',$publish) }
    $output = & pwsh @arguments 2>&1 | Out-String
    $code = $LASTEXITCODE
    $output | Set-Content -LiteralPath (Join-Path $fixtureRoot "$name.log")
    if (($code -eq 0) -ne $success -or (-not $success -and $output -notmatch $diagnostic)) {
        $failures.Add("$name expected success=$success; exit=$code; output=$output")
        Write-Output "FAIL $name (exit $code)"
    } else { $script:passed++; Write-Output "PASS $name (exit $code)" }
}

$valid = New-Fixture 'valid'
Check 'valid-source' $valid $true
foreach ($missing in $newFiles) {
    $name = switch -Wildcard ($missing) {
        '*Xaml*' { 'missing-winui-record-and-file' }
        '*ThemeHelpers*' { 'missing-theme-record-and-file' }
        '*PS2EXE*' { 'missing-wrapper-record-and-file' }
    }
    $root = New-Fixture $name
    $path = [IO.Path]::GetFullPath((Join-Path $root "TheConnectorApp/Licenses/$missing"))
    if (-not $path.StartsWith($fixtureRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Fixture mutation escaped its root.' }
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    $manifest = Get-Content (Join-Path $root 'TheConnectorApp/Licenses/manifest.json') -Raw | ConvertFrom-Json
    $manifest.files = @($manifest.files | Where-Object path -ne $missing)
    Save-Manifest $root $manifest
    Check $name $root $false 'must contain exactly|missing required files'
}

if (-not $LegacyOmissionBaseline) {
    $publish = Join-Path $fixtureRoot 'publish'
    $null = New-Item -ItemType Directory -Path $publish
    Copy-Item -LiteralPath (Join-Path $valid 'TheConnectorApp/Licenses') -Destination (Join-Path $publish 'Licenses') -Recurse
    Check 'valid-publish-copy' $valid $true '' $publish
    foreach ($missing in $newFiles) {
        $root = New-Fixture ('missing-file-' + [IO.Path]::GetFileNameWithoutExtension($missing))
        Remove-Item -LiteralPath (Join-Path $root "TheConnectorApp/Licenses/$missing")
        Check ('missing-file-' + [IO.Path]::GetFileNameWithoutExtension($missing)) $root $false 'Source license directory is missing'
    }
    $root = New-Fixture 'altered-source'
    Add-Content -LiteralPath (Join-Path $root "TheConnectorApp/Licenses/$($newFiles[0])") -Value 'fixture mutation'
    Check 'altered-source' $root $false 'Source hash mismatch'
    Add-Content -LiteralPath (Join-Path $publish "Licenses/$($newFiles[1])") -Value 'fixture mutation'
    Check 'altered-publish' $valid $false 'Published hash mismatch' $publish
    $root = New-Fixture 'extra-file'
    Set-Content -LiteralPath (Join-Path $root 'TheConnectorApp/Licenses/extra.txt') -Value 'fixture extra'
    Check 'extra-file' $root $false 'untracked files'
    $root = New-Fixture 'wrong-release'
    $manifest = Get-Content (Join-Path $root 'TheConnectorApp/Licenses/manifest.json') -Raw | ConvertFrom-Json
    $manifest.releaseVersion='0.0.0'
    Save-Manifest $root $manifest
    Check 'wrong-release' $root $false 'does not match project Version'
    foreach ($component in @('Microsoft.UI.Xaml','Microsoft.Internal.Windows.Terminal.ThemeHelpers','Microsoft Terminal','PS2EXE installer wrapper')) {
        $root = New-Fixture ('missing-component-' + $component.Replace(' ', '-'))
        $manifest = Get-Content (Join-Path $root 'TheConnectorApp/Licenses/manifest.json') -Raw | ConvertFrom-Json
        foreach ($entry in $manifest.files) { if ($entry.component -eq $component) { $entry.component='fixture wrong component' } }
        Save-Manifest $root $manifest
        Check ('missing-component-' + $component.Replace(' ', '-')) $root $false 'missing components'
    }
    $hash=(Get-FileHash -LiteralPath (Join-Path $valid "TheConnectorApp/Licenses/$($newFiles[0])") -Algorithm SHA256).Hash
    if ($hash -ne '394500B97C5F2F7CBB18FD9AA3A9BCC4E11F48B6423AA1E48F3E9C1BBE4A9FEA') { throw 'WinUI terms differ from the pinned binary package bytes.' }
    Write-Output 'PASS pinned WinUI byte identity'
    $passed++
    $wrapperPath = Join-Path $valid 'TheConnectorApp/Licenses/installer/PS2EXE-1.0.18-NOTICE.txt'
    $wrapperText = [Text.UTF8Encoding]::new($false, $true).GetString([IO.File]::ReadAllBytes($wrapperPath))
    $marker = "BEGIN COMPLETE UPSTREAM LICENSE`r`n"
    $offset = $wrapperText.IndexOf($marker, [StringComparison]::Ordinal)
    if ($offset -lt 0) { throw 'Wrapper notice is missing the complete upstream license boundary.' }
    $licenseText = $wrapperText.Substring($offset + $marker.Length)
    $encoding = [Text.Encoding]::GetEncoding(1252, [Text.EncoderFallback]::ExceptionFallback, [Text.DecoderFallback]::ExceptionFallback)
    $originalBytes = $encoding.GetBytes($licenseText)
    $originalHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($originalBytes))
    if ($originalHash -ne '31CBB7C4A4EC3D46302BAC50DCC509FD5FC12AEC8FC47325C2739E79C5C8D3F5') { throw 'Wrapper terms differ from the pinned Windows-1252 license capture.' }
    Write-Output 'PASS pinned wrapper license text and UTF-8 conversion'
    $passed++
}
Write-Output "License-bundle fixtures: $passed passed, $($failures.Count) failed. Evidence: $fixtureRoot"
if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
