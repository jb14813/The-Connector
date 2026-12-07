[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$OutputPath,

    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot),

    [string]$StageRoot,

    [string]$InstallerPath,

    # The reviewed release record; defaults to docs/compliance/release-identity.json.
    [string]$ReleaseIdentityPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseIdentity.ps1')

function Assert-Condition {
    param(
        [Parameter(Mandatory)][bool]$Condition,
        [Parameter(Mandatory)][string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function ConvertTo-FourPartVersion {
    param([Parameter(Mandatory)][version]$Version)

    [version]::new(
        $Version.Major,
        $Version.Minor,
        $(if ($Version.Build -ge 0) { $Version.Build } else { 0 }),
        $(if ($Version.Revision -ge 0) { $Version.Revision } else { 0 }))
}

function Get-TreeManifestIdentity {
    param([Parameter(Mandatory)][string]$Root)

    $resolved = (Resolve-Path -LiteralPath $Root -ErrorAction Stop).Path
    $lines = @(
        Get-ChildItem -LiteralPath $resolved -File -Recurse |
            Sort-Object FullName |
            ForEach-Object {
                $relative = [IO.Path]::GetRelativePath($resolved, $_.FullName).Replace('\', '/')
                "$relative|$($_.Length)|$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)"
            }
    )
    $bytes = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))
    [pscustomobject]@{
        Root = $resolved
        Files = $lines.Count
        Digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    }
}

function Get-StableHash {
    param([Parameter(Mandatory)][string]$Value)

    [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Value)))
}

function Get-DeterministicSerial {
    param([Parameter(Mandatory)][string]$Identity)

    $hex = (Get-StableHash $Identity).Substring(0, 32).ToLowerInvariant().ToCharArray()
    $hex[12] = '5'
    $hex[16] = '8'
    $uuid = '{0}-{1}-{2}-{3}-{4}' -f @(
        (-join $hex[0..7])
        (-join $hex[8..11])
        (-join $hex[12..15])
        (-join $hex[16..19])
        (-join $hex[20..31])
    )
    "urn:uuid:$uuid"
}

function Get-ArtifactComponent {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$BomRef,
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$RelativePath,
        [Parameter(Mandatory)][string]$ExpectedVersion,
        [Parameter(Mandatory)][string]$ExpectedSha256
    )

    $resolved = (Resolve-Path -LiteralPath $Path -ErrorAction Stop).Path
    $item = Get-Item -LiteralPath $resolved
    $actualVersion = (ConvertTo-FourPartVersion $item.VersionInfo.FileVersionRaw).ToString()
    $actualSha256 = (Get-FileHash -LiteralPath $resolved -Algorithm SHA256).Hash
    Assert-Condition ($actualVersion -eq $ExpectedVersion) "$Name version mismatch: expected $ExpectedVersion, got $actualVersion."
    Assert-Condition ($actualSha256 -eq $ExpectedSha256) "$Name SHA-256 mismatch: expected $ExpectedSha256, got $actualSha256."

    [ordered]@{
        type = 'file'
        'bom-ref' = $BomRef
        group = 'Independent Project'
        name = $Name
        version = $actualVersion
        hashes = @(
            [ordered]@{
                alg = 'SHA-256'
                content = $actualSha256
            }
        )
        properties = @(
            [ordered]@{
                name = 'theconnector:release-path'
                value = $RelativePath
            }
        )
    }
}

function Get-LicenseComponents {
    param([Parameter(Mandatory)][object[]]$Records)

    $groups = @($Records | Group-Object -Property { "$($_.component)`0$($_.version)" } | Sort-Object Name)
    foreach ($group in $groups) {
        $records = @($group.Group | Sort-Object path)
        $name = [string]$records[0].component
        $version = [string]$records[0].version
        $bomRef = 'theconnector:license:{0}' -f (Get-StableHash "$name`0$version").Substring(0, 24).ToLowerInvariant()
        $properties = [Collections.Generic.List[object]]::new()
        $properties.Add([ordered]@{
            name = 'theconnector:source-kind'
            value = 'license-manifest'
        })

        for ($index = 0; $index -lt $records.Count; $index++) {
            $record = $records[$index]
            $prefix = 'theconnector:license-record:{0:D2}' -f ($index + 1)
            $properties.Add([ordered]@{ name = "$prefix`:path"; value = [string]$record.path })
            $properties.Add([ordered]@{ name = "$prefix`:sha256"; value = [string]$record.sha256 })
            $properties.Add([ordered]@{ name = "$prefix`:license"; value = [string]$record.license })
            $properties.Add([ordered]@{ name = "$prefix`:source"; value = [string]$record.source })
        }

        $licenses = @($records.license | Sort-Object -Unique | ForEach-Object {
            [ordered]@{
                license = [ordered]@{ name = [string]$_ }
            }
        })

        [ordered]@{
            type = 'library'
            'bom-ref' = $bomRef
            name = $name
            version = $version
            licenses = $licenses
            properties = $properties.ToArray()
        }
    }
}

function Write-Utf8Json {
    param(
        [Parameter(Mandatory)][object]$Value,
        [Parameter(Mandatory)][string]$Path
    )

    $fullPath = [IO.Path]::GetFullPath($Path)
    $directory = Split-Path -Parent $fullPath
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }

    $json = ($Value | ConvertTo-Json -Depth 100).Replace("`r`n", "`n").Replace("`r", "`n")
    [IO.File]::WriteAllText($fullPath, "$json`n", [Text.UTF8Encoding]::new($false))
}

$projectRootResolved = (Resolve-Path -LiteralPath $ProjectRoot -ErrorAction Stop).Path
if ([string]::IsNullOrWhiteSpace($StageRoot)) {
    $StageRoot = Join-Path $projectRootResolved 'Testing_env\TheConnector'
}
if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
    $InstallerPath = Join-Path $projectRootResolved 'Testing_env\Installer.exe'
}
if ([string]::IsNullOrWhiteSpace($ReleaseIdentityPath)) {
    $ReleaseIdentityPath = Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved
}

$identity = Get-ReleaseIdentity -Path $ReleaseIdentityPath
$release = [ordered]@{
    Version = [string]$identity.release.version
    SourceTag = [string]$identity.release.sourceTag
    SourceCommit = [string]$identity.release.sourceCommit
    TagTimestamp = [string]$identity.release.tagTimestamp
    SourceUrl = [string]$identity.release.sourceUrl
    StageFileCount = [int]$identity.stage.files
    StageDigest = [string]$identity.stage.sha256
    FzFileCount = [int]$identity.stage.fzconnectorFiles
    FzDigest = [string]$identity.stage.fzconnectorSha256
}
$connectorArtifact = $identity.artifacts.connector
$installerArtifact = $identity.artifacts.installer
$fzArtifact = $identity.artifacts.fzconnector
$distributionRef = "theconnector:distribution:$($release.Version)"
$connectorRef = "theconnector:file:connector:$($connectorArtifact.version)"
$installerRef = "theconnector:file:installer:$($installerArtifact.version)"
$fzRef = "theconnector:file:fzconnector:$($fzArtifact.version)"

$stageRootResolved = (Resolve-Path -LiteralPath $StageRoot -ErrorAction Stop).Path
$installerResolved = (Resolve-Path -LiteralPath $InstallerPath -ErrorAction Stop).Path
$outputResolved = [IO.Path]::GetFullPath($OutputPath)
$stagePrefix = $stageRootResolved.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
Assert-Condition (-not $outputResolved.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase)) 'SBOM output must not be written inside Testing_env.'

$tagCommit = (& git -C $projectRootResolved rev-parse "$($release.SourceTag)^{}" 2>&1 | Out-String).Trim()
Assert-Condition ($LASTEXITCODE -eq 0) "Could not resolve source tag $($release.SourceTag)."
Assert-Condition ($tagCommit -eq $release.SourceCommit) "Source tag mismatch: expected $($release.SourceCommit), got $tagCommit."

$origin = (& git -C $projectRootResolved remote get-url origin 2>&1 | Out-String).Trim()
Assert-Condition ($LASTEXITCODE -eq 0) 'Could not read the Git origin URL.'
Assert-Condition ($origin -eq $release.SourceUrl) "Unexpected Git origin: $origin"

$tagTimestampText = (& git -C $projectRootResolved for-each-ref "refs/tags/$($release.SourceTag)" '--format=%(taggerdate:iso-strict)' 2>&1 | Out-String).Trim()
$tagTimestamp = ([DateTimeOffset]::Parse($tagTimestampText)).UtcDateTime.ToString('o')
Assert-Condition ($tagTimestamp -eq $release.TagTimestamp) "Tag timestamp mismatch: expected $($release.TagTimestamp), got $tagTimestamp."

$manifestPath = Join-Path $projectRootResolved 'TheConnectorApp\Licenses\manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$records = @($manifest.files)
Assert-Condition ($manifest.releaseVersion -eq $release.Version) "License manifest release mismatch: $($manifest.releaseVersion)."
# The counts follow from the audited manifest; Test-LicenseBundle.ps1 checks
# every record against its file, and the checked-in SBOM is compared byte for
# byte with this output, so a changed manifest cannot pass unnoticed.
Assert-Condition ($records.Count -gt 0) 'License manifest contains no file records.'
$licenseComponents = @(Get-LicenseComponents -Records $records)
Assert-Condition ($licenseComponents.Count -eq (Get-LicenseComponentGroupCount -Records $records)) 'License components do not cover every component/version identity in the manifest.'

$stageIdentity = Get-TreeManifestIdentity -Root $stageRootResolved
$fzRoot = Join-Path $stageRootResolved 'fzconnector'
$fzIdentity = Get-TreeManifestIdentity -Root $fzRoot
Assert-Condition ($stageIdentity.Files -eq $release.StageFileCount) "Stage file count mismatch: expected $($release.StageFileCount), got $($stageIdentity.Files)."
Assert-Condition ($stageIdentity.Digest -eq $release.StageDigest) "Stage digest mismatch: expected $($release.StageDigest), got $($stageIdentity.Digest)."
Assert-Condition ($fzIdentity.Files -eq $release.FzFileCount) "FZConnector file count mismatch: expected $($release.FzFileCount), got $($fzIdentity.Files)."
Assert-Condition ($fzIdentity.Digest -eq $release.FzDigest) "FZConnector digest mismatch: expected $($release.FzDigest), got $($fzIdentity.Digest)."

$connectorComponent = Get-ArtifactComponent `
    -Name ([string]$connectorArtifact.name) `
    -BomRef $connectorRef `
    -Path (Join-Path $stageRootResolved ([IO.Path]::GetFileName([string]$identity.artifacts.connector.releasePath))) `
    -RelativePath ([string]$connectorArtifact.releasePath) `
    -ExpectedVersion ([string]$connectorArtifact.version) `
    -ExpectedSha256 ([string]$connectorArtifact.sha256)
$installerComponent = Get-ArtifactComponent `
    -Name ([string]$installerArtifact.name) `
    -BomRef $installerRef `
    -Path $installerResolved `
    -RelativePath ([string]$installerArtifact.releasePath) `
    -ExpectedVersion ([string]$installerArtifact.version) `
    -ExpectedSha256 ([string]$installerArtifact.sha256)
$fzComponent = Get-ArtifactComponent `
    -Name ([string]$fzArtifact.name) `
    -BomRef $fzRef `
    -Path (Join-Path $fzRoot 'fzconnector.exe') `
    -RelativePath ([string]$fzArtifact.releasePath) `
    -ExpectedVersion ([string]$fzArtifact.version) `
    -ExpectedSha256 ([string]$fzArtifact.sha256)

$allLicenseRefs = @($licenseComponents | ForEach-Object { $_['bom-ref'] })
$fzLicenseRefs = @($licenseComponents | Where-Object {
    @($_.properties | Where-Object {
        $_.name -match ':path$' -and $_.value.StartsWith('fzconnector/', [StringComparison]::Ordinal)
    }).Count -gt 0
} | ForEach-Object { $_['bom-ref'] })

$serialIdentity = @(
    $release.Version,
    $release.SourceTag,
    $release.SourceCommit,
    $connectorComponent.hashes[0].content,
    $installerComponent.hashes[0].content,
    $fzComponent.hashes[0].content,
    $release.StageDigest,
    $release.FzDigest
) -join '|'

$document = [ordered]@{
    '$schema' = 'http://cyclonedx.org/schema/bom-1.6.schema.json'
    bomFormat = 'CycloneDX'
    specVersion = '1.6'
    serialNumber = Get-DeterministicSerial -Identity $serialIdentity
    version = 1
    metadata = [ordered]@{
        timestamp = $release.TagTimestamp
        supplier = [ordered]@{ name = 'Independent Project' }
        component = [ordered]@{
            type = 'application'
            'bom-ref' = $distributionRef
            group = 'Independent Project'
            supplier = [ordered]@{ name = 'Independent Project' }
            name = 'The Connector distribution'
            version = $release.Version
            externalReferences = @(
                [ordered]@{
                    type = 'vcs'
                    url = $release.SourceUrl
                }
            )
            properties = @(
                [ordered]@{ name = 'theconnector:source-tag'; value = $release.SourceTag },
                [ordered]@{ name = 'theconnector:source-commit'; value = $release.SourceCommit },
                [ordered]@{ name = 'theconnector:stage-file-count'; value = [string]$release.StageFileCount },
                [ordered]@{ name = 'theconnector:stage-manifest-sha256'; value = $release.StageDigest },
                [ordered]@{ name = 'theconnector:fzconnector-file-count'; value = [string]$release.FzFileCount },
                [ordered]@{ name = 'theconnector:fzconnector-manifest-sha256'; value = $release.FzDigest }
            )
        }
    }
    components = @($connectorComponent, $installerComponent, $fzComponent) + $licenseComponents
    dependencies = @(
        [ordered]@{
            ref = $distributionRef
            dependsOn = @($connectorRef, $installerRef)
        },
        [ordered]@{
            ref = $connectorRef
            dependsOn = @($fzRef) + $allLicenseRefs
        },
        [ordered]@{
            ref = $fzRef
            dependsOn = $fzLicenseRefs
        },
        [ordered]@{
            ref = $installerRef
            dependsOn = @()
        }
    )
}

Write-Utf8Json -Value $document -Path $outputResolved
[pscustomobject]@{
    OutputPath = $outputResolved
    Sha256 = (Get-FileHash -LiteralPath $outputResolved -Algorithm SHA256).Hash
    LicenseRecords = $records.Count
    LicenseComponents = $licenseComponents.Count
    StageFiles = $stageIdentity.Files
    StageDigest = $stageIdentity.Digest
    FzConnectorFiles = $fzIdentity.Files
    FzConnectorDigest = $fzIdentity.Digest
}
