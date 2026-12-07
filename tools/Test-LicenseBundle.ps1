[CmdletBinding()]
param(
    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$PublishPath
)

$ErrorActionPreference = 'Stop'

$licenseRoot = Join-Path $ProjectRoot 'TheConnectorApp\Licenses'
$manifestPath = Join-Path $licenseRoot 'manifest.json'
$projectPath = Join-Path $ProjectRoot 'TheConnectorApp\TheConnectorApp.csproj'
$attributesPath = Join-Path $ProjectRoot '.gitattributes'

$requiredFiles = @(
    'THIRD-PARTY-NOTICES.txt',
    'installer/PS2EXE-1.0.18-NOTICE.txt',
    'managed/BouncyCastle.Cryptography-LICENSE.txt',
    'managed/FluentFTP-LICENSE.txt',
    'managed/Microsoft-.NET-Library-License.txt',
    'managed/Microsoft.Extensions.DependencyInjection.Abstractions-LICENSE.txt',
    'managed/Microsoft.Extensions.DependencyInjection.Abstractions-THIRD-PARTY-NOTICES.txt',
    'managed/Microsoft.Extensions.Logging.Abstractions-LICENSE.txt',
    'managed/Microsoft.Extensions.Logging.Abstractions-THIRD-PARTY-NOTICES.txt',
    'managed/Microsoft.Web.WebView2-LICENSE.txt',
    'managed/Microsoft.Web.WebView2-NOTICE.txt',
    'managed/SSH.NET-LICENSE.txt',
    'managed/SSH.NET-THIRD-PARTY-NOTICES.txt',
    'managed/dotnet-runtime-LICENSE.txt',
    'managed/dotnet-runtime-THIRD-PARTY-NOTICES.txt',
    'managed/dotnet-windowsdesktop-LICENSE.txt',
    'fzconnector/FZConnector-GPL-3.0.txt',
    'fzconnector/SQLite-PUBLIC-DOMAIN.txt',
    'fzconnector/SOURCE-CODE.txt',
    'fzconnector/libfilezilla-GPL-2.0.txt',
    'fzconnector/libwinpthread-LICENSE.txt',
    'fzconnector/nlohmann-json-MIT.txt',
    'fzconnector/pugixml-MIT.txt',
    'fzconnector/wxWidgets-gpl.txt',
    'fzconnector/wxWidgets-bundled-expat-LICENSE.txt',
    'fzconnector/wxWidgets-bundled-libjpeg-turbo-LICENSE.txt',
    'fzconnector/wxWidgets-bundled-libpng-LICENSE.txt',
    'fzconnector/wxWidgets-bundled-libtiff-LICENSE.txt',
    'fzconnector/wxWidgets-bundled-regex-LICENSE.txt',
    'fzconnector/wxWidgets-bundled-zlib-LICENSE.txt',
    'fzconnector/wxWidgets-lgpl.txt',
    'fzconnector/wxWidgets-licence.txt',
    'fzconnector/wxWidgets-licendoc.txt',
    'fzconnector/wxWidgets-preamble.txt',
    'fzconnector/wxWidgets-xserver.txt',
    'tightvnc/SOURCE-CODE.txt',
    'tightvnc/TightVNC-GPL-2.0.txt',
    'terminal/Microsoft-Terminal-LICENSE.txt',
    'terminal/Microsoft-Terminal-NOTICE.txt',
    'terminal/Microsoft-UI-Xaml-2.8.4-LICENSE.txt',
    'terminal/Microsoft-ThemeHelpers-0.8.250811004-STATUS.txt',
    'terminal/Microsoft-Windows-CppWinRT-2.0.250303.1-LICENSE.txt',
    'terminal/Microsoft-Windows-ImplementationLibrary-1.0.240122.1-LICENSE.txt',
    'terminal/Microsoft-Windows-ImplementationLibrary-1.0.240122.1-ThirdPartyNotices.txt',
    'terminal/fmt-11.1.4-LICENSE.txt',
    'terminal/ms-gsl-3.1.0-LICENSE.txt',
    'terminal/CLI11-2.4.2-LICENSE.txt',
    'terminal/cmark-0.30.3-LICENSE.txt',
    'terminal/JsonCpp-1.9.5-LICENSE.txt'
)

$requiredComponents = @(
    '.NET Runtime',
    '.NET Windows Desktop Runtime',
    'BouncyCastle.Cryptography',
    'FluentFTP',
    'FZConnector',
    'PS2EXE installer wrapper',
    'libfilezilla',
    'libwinpthread',
    'nlohmann/json',
    'Microsoft .NET Library components',
    'Microsoft.Extensions.DependencyInjection.Abstractions',
    'Microsoft.Extensions.Logging.Abstractions',
    'Microsoft.Web.WebView2',
    'pugixml',
    'SQLite',
    'SSH.NET',
    'TightVNC Viewer',
    'wxWidgets',
    'wxWidgets bundled Expat',
    'wxWidgets bundled libjpeg-turbo',
    'wxWidgets bundled libpng',
    'wxWidgets bundled libtiff',
    'wxWidgets bundled regex',
    'wxWidgets bundled zlib',
    'Microsoft Terminal',
    'Microsoft.UI.Xaml',
    'Microsoft.Internal.Windows.Terminal.ThemeHelpers',
    'Microsoft.Windows.CppWinRT',
    'Microsoft.Windows.ImplementationLibrary',
    'Terminal bundled fmt',
    'Terminal bundled Microsoft GSL',
    'Terminal bundled CLI11',
    'Terminal bundled cmark',
    'Terminal bundled JsonCpp'
)

function Assert-Condition {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Get-NormalizedRelativeFiles {
    param([string]$Root)

    @(Get-ChildItem -LiteralPath $Root -Recurse -File | ForEach-Object {
        [System.IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
    } | Sort-Object)
}

function Assert-BundleFiles {
    param(
        [string]$Root,
        [object[]]$Entries,
        [string]$Label
    )

    Assert-Condition (Test-Path -LiteralPath $Root -PathType Container) "$Label license directory is missing: $Root"

    $expected = @('manifest.json') + @($Entries.path)
    $actual = Get-NormalizedRelativeFiles $Root
    $missing = @($expected | Where-Object { $_ -notin $actual })
    $unexpected = @($actual | Where-Object { $_ -notin $expected })

    Assert-Condition ($missing.Count -eq 0) "$Label license directory is missing: $($missing -join ', ')"
    Assert-Condition ($unexpected.Count -eq 0) "$Label license directory has untracked files: $($unexpected -join ', ')"

    foreach ($entry in $Entries) {
        $candidate = Join-Path $Root ($entry.path.Replace('/', '\'))
        $actualHash = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
        Assert-Condition ($actualHash -eq $entry.sha256) "$Label hash mismatch for $($entry.path)"
    }
}

Assert-Condition (Test-Path -LiteralPath $manifestPath -PathType Leaf) "License manifest is missing: $manifestPath"
Assert-Condition (Test-Path -LiteralPath $projectPath -PathType Leaf) "Project file is missing: $projectPath"
Assert-Condition (Test-Path -LiteralPath $attributesPath -PathType Leaf) "Git attributes file is missing: $attributesPath"
Assert-Condition ((Get-Content -LiteralPath $attributesPath) -contains '/TheConnectorApp/Licenses/** -text whitespace=-trailing-space') 'License files must be byte-preserved by the exact .gitattributes rule.'

$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
Assert-Condition ($manifest.schemaVersion -eq 1) 'License manifest schemaVersion must be 1.'
Assert-Condition (-not [string]::IsNullOrWhiteSpace($manifest.releaseVersion)) 'License manifest releaseVersion is missing.'

$entries = @($manifest.files)
Assert-Condition ($entries.Count -eq $requiredFiles.Count) "License manifest must contain exactly $($requiredFiles.Count) files; found $($entries.Count)."

foreach ($entry in $entries) {
    Assert-Condition (-not [string]::IsNullOrWhiteSpace($entry.path)) 'License manifest contains an empty path.'
    Assert-Condition ($entry.path -notmatch '\\') "License manifest paths must use forward slashes: $($entry.path)"
    Assert-Condition ($entry.sha256 -match '^[A-F0-9]{64}$') "License manifest has an invalid SHA-256 for $($entry.path)."
    Assert-Condition (-not [string]::IsNullOrWhiteSpace($entry.component)) "License manifest component is missing for $($entry.path)."
    Assert-Condition (-not [string]::IsNullOrWhiteSpace($entry.version)) "License manifest version is missing for $($entry.path)."
    Assert-Condition (-not [string]::IsNullOrWhiteSpace($entry.license)) "License manifest license is missing for $($entry.path)."
    Assert-Condition (-not [string]::IsNullOrWhiteSpace($entry.source)) "License manifest source is missing for $($entry.path)."
}

$manifestPaths = @($entries.path | Sort-Object)
$missingRequired = @($requiredFiles | Where-Object { $_ -notin $manifestPaths })
$unexpectedManifest = @($manifestPaths | Where-Object { $_ -notin $requiredFiles })
Assert-Condition ($missingRequired.Count -eq 0) "License manifest is missing required files: $($missingRequired -join ', ')"
Assert-Condition ($unexpectedManifest.Count -eq 0) "License manifest contains unexpected files: $($unexpectedManifest -join ', ')"

$components = @($entries.component | Sort-Object -Unique)
$missingComponents = @($requiredComponents | Where-Object { $_ -notin $components })
Assert-Condition ($missingComponents.Count -eq 0) "License manifest is missing components: $($missingComponents -join ', ')"

[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$projectVersion = [string]$project.Project.PropertyGroup.Version
Assert-Condition ($manifest.releaseVersion -eq $projectVersion) "License manifest releaseVersion $($manifest.releaseVersion) does not match project Version $projectVersion."

Assert-BundleFiles -Root $licenseRoot -Entries $entries -Label 'Source'

if (-not [string]::IsNullOrWhiteSpace($PublishPath)) {
    $publishedLicenseRoot = Join-Path $PublishPath 'Licenses'
    Assert-BundleFiles -Root $publishedLicenseRoot -Entries $entries -Label 'Published'
}

Write-Output "License bundle verified: $($entries.Count) files, $($components.Count) components, release $($manifest.releaseVersion)."
