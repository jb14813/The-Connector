[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$SbomPath,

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

function Get-PropertyValue {
    param(
        [Parameter(Mandatory)][object[]]$Properties,
        [Parameter(Mandatory)][string]$Name
    )

    $matches = @($Properties | Where-Object { $_.name -eq $Name })
    Assert-Condition ($matches.Count -eq 1) "Expected exactly one SBOM property '$Name'; found $($matches.Count)."
    [string]$matches[0].value
}

function Get-LicenseRecordSet {
    param([Parameter(Mandatory)][object[]]$Components)

    @(
        foreach ($component in $Components) {
            $properties = @($component.properties)
            $pathProperties = @($properties | Where-Object {
                $_.name -match '^theconnector:license-record:(\d+):path$'
            } | Sort-Object name)
            foreach ($pathProperty in $pathProperties) {
                $match = [regex]::Match($pathProperty.name, '^theconnector:license-record:(\d+):path$')
                $prefix = "theconnector:license-record:$($match.Groups[1].Value)"
                @(
                    [string]$component.name,
                    [string]$component.version,
                    [string]$pathProperty.value,
                    (Get-PropertyValue -Properties $properties -Name "$prefix`:sha256"),
                    (Get-PropertyValue -Properties $properties -Name "$prefix`:license"),
                    (Get-PropertyValue -Properties $properties -Name "$prefix`:source")
                ) -join "`0"
            }
        }
    ) | Sort-Object
}

$projectRootResolved = (Resolve-Path -LiteralPath $ProjectRoot -ErrorAction Stop).Path
$sbomResolved = (Resolve-Path -LiteralPath $SbomPath -ErrorAction Stop).Path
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
$version = [string]$identity.release.version

$sbom = Get-Content -LiteralPath $sbomResolved -Raw | ConvertFrom-Json -DateKind String
Assert-Condition ($sbom.'$schema' -eq 'http://cyclonedx.org/schema/bom-1.6.schema.json') 'SBOM schema URI is not CycloneDX 1.6.'
Assert-Condition ($sbom.bomFormat -eq 'CycloneDX') 'SBOM bomFormat must be CycloneDX.'
Assert-Condition ($sbom.specVersion -eq '1.6') 'SBOM specVersion must be 1.6.'
Assert-Condition ($sbom.version -eq 1) 'SBOM document version must be 1.'
Assert-Condition ($sbom.serialNumber -match '^urn:uuid:[0-9a-f]{8}-[0-9a-f]{4}-5[0-9a-f]{3}-8[0-9a-f]{3}-[0-9a-f]{12}$') 'SBOM serialNumber is not the deterministic UUID form.'
Assert-Condition ($sbom.metadata.timestamp -eq $identity.release.tagTimestamp) "SBOM timestamp must be the immutable $($identity.release.sourceTag) tag timestamp."
Assert-Condition ($sbom.metadata.supplier.name -eq 'Independent Project') 'SBOM supplier is incorrect.'
Assert-Condition ($sbom.metadata.component.'bom-ref' -eq "theconnector:distribution:$version") 'SBOM distribution bom-ref is incorrect.'
Assert-Condition ($sbom.metadata.component.version -eq $version) 'SBOM distribution version is incorrect.'

$metadataProperties = @($sbom.metadata.component.properties)
Assert-Condition ((Get-PropertyValue $metadataProperties 'theconnector:source-tag') -eq $identity.release.sourceTag) 'SBOM source tag is incorrect.'
Assert-Condition ((Get-PropertyValue $metadataProperties 'theconnector:source-commit') -eq $identity.release.sourceCommit) 'SBOM source commit is incorrect.'
Assert-Condition ((Get-PropertyValue $metadataProperties 'theconnector:stage-file-count') -eq [string]$identity.stage.files) 'SBOM stage file count is incorrect.'
Assert-Condition ((Get-PropertyValue $metadataProperties 'theconnector:stage-manifest-sha256') -eq $identity.stage.sha256) 'SBOM stage digest is incorrect.'
Assert-Condition ((Get-PropertyValue $metadataProperties 'theconnector:fzconnector-file-count') -eq [string]$identity.stage.fzconnectorFiles) 'SBOM FZConnector file count is incorrect.'
Assert-Condition ((Get-PropertyValue $metadataProperties 'theconnector:fzconnector-manifest-sha256') -eq $identity.stage.fzconnectorSha256) 'SBOM FZConnector digest is incorrect.'

$components = @($sbom.components)
$bomRefs = @($components | ForEach-Object { [string]$_.'bom-ref' })
Assert-Condition ($bomRefs.Count -eq @($bomRefs | Sort-Object -Unique).Count) 'SBOM component bom-ref values must be unique.'

foreach ($key in @('connector', 'installer', 'fzconnector')) {
    $expected = $identity.artifacts.$key
    $artifact = @($components | Where-Object { $_.name -eq $expected.name })
    Assert-Condition ($artifact.Count -eq 1) "Expected one artifact component '$($expected.name)'; found $($artifact.Count)."
    Assert-Condition ($artifact[0].version -eq $expected.version) "$($expected.name) version is incorrect."
    Assert-Condition ($artifact[0].hashes[0].alg -eq 'SHA-256') "$($expected.name) hash algorithm is incorrect."
    Assert-Condition ($artifact[0].hashes[0].content -eq $expected.sha256) "$($expected.name) hash is incorrect."
}

$licenseComponents = @($components | Where-Object {
    @($_.properties | Where-Object {
        $_.name -eq 'theconnector:source-kind' -and $_.value -eq 'license-manifest'
    }).Count -eq 1
})
$manifest = Get-Content -LiteralPath (Join-Path $projectRootResolved 'TheConnectorApp\Licenses\manifest.json') -Raw | ConvertFrom-Json
$manifestRecords = @($manifest.files)
$expectedComponentCount = Get-LicenseComponentGroupCount -Records $manifestRecords
Assert-Condition ($licenseComponents.Count -eq $expectedComponentCount) "Expected $expectedComponentCount license components from the manifest; found $($licenseComponents.Count)."

$expectedRecords = @($manifestRecords | ForEach-Object {
    @([string]$_.component, [string]$_.version, [string]$_.path, [string]$_.sha256, [string]$_.license, [string]$_.source) -join "`0"
} | Sort-Object)
$actualRecords = @(Get-LicenseRecordSet -Components $licenseComponents)
Assert-Condition ($expectedRecords.Count -gt 0) 'License manifest contains no file records.'
Assert-Condition ($actualRecords.Count -eq $expectedRecords.Count) "SBOM must preserve all $($expectedRecords.Count) license records; found $($actualRecords.Count)."
$recordDifference = @(Compare-Object -ReferenceObject $expectedRecords -DifferenceObject $actualRecords)
Assert-Condition ($recordDifference.Count -eq 0) 'SBOM license record paths, hashes, licenses, or sources do not match the audited manifest.'

foreach ($requiredDependency in @(
    "theconnector:distribution:$version",
    "theconnector:file:connector:$($identity.artifacts.connector.version)",
    "theconnector:file:fzconnector:$($identity.artifacts.fzconnector.version)"
)) {
    Assert-Condition (@($sbom.dependencies | Where-Object ref -eq $requiredDependency).Count -eq 1) "Missing dependency entry '$requiredDependency'."
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("connector-sbom-verify-{0}" -f [guid]::NewGuid().ToString('N'))
$temporarySbom = Join-Path $tempRoot 'expected.json'
New-Item -ItemType Directory -Path $tempRoot | Out-Null
try {
    & (Join-Path $projectRootResolved 'tools\New-ReleaseSbom.ps1') `
        -OutputPath $temporarySbom `
        -ProjectRoot $projectRootResolved `
        -StageRoot $StageRoot `
        -InstallerPath $InstallerPath `
        -ReleaseIdentityPath $ReleaseIdentityPath | Out-Null

    $candidateBytes = [IO.File]::ReadAllBytes($sbomResolved)
    $generatedBytes = [IO.File]::ReadAllBytes($temporarySbom)
    $bytesEqual = $candidateBytes.Length -eq $generatedBytes.Length -and
        [Convert]::ToBase64String($candidateBytes) -ceq [Convert]::ToBase64String($generatedBytes)
    Assert-Condition $bytesEqual 'SBOM is not the deterministic document for the current release inputs.'
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

[pscustomobject]@{
    SbomPath = $sbomResolved
    Sha256 = (Get-FileHash -LiteralPath $sbomResolved -Algorithm SHA256).Hash
    Components = $components.Count
    LicenseComponents = $licenseComponents.Count
    LicenseRecords = $actualRecords.Count
    Deterministic = $true
}
