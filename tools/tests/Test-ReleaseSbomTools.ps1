[CmdletBinding()]
param(
    [string]$ProjectRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Condition {
    param(
        [Parameter(Mandatory)][bool]$Condition,
        [Parameter(Mandatory)][string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Assert-ScriptFails {
    param(
        [Parameter(Mandatory)][string]$ScriptPath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$Label
    )

    $output = & pwsh -NoProfile -File $ScriptPath @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0) {
        throw "$Label succeeded unexpectedly:`n$output"
    }
}

function Write-TestJson {
    param(
        [Parameter(Mandatory)][object]$Value,
        [Parameter(Mandatory)][string]$Path
    )

    $json = $Value | ConvertTo-Json -Depth 100
    [IO.File]::WriteAllText($Path, "$json`n", [Text.UTF8Encoding]::new($false))
}

$projectRootResolved = [IO.Path]::GetFullPath($ProjectRoot)
. (Join-Path $projectRootResolved 'tools\ReleaseIdentity.ps1')
$identity = Get-ReleaseIdentity -Path (Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved)
$version = [string]$identity.release.version
$manifest = Get-Content -LiteralPath (Join-Path $projectRootResolved 'TheConnectorApp\Licenses\manifest.json') -Raw | ConvertFrom-Json
$manifestRecords = @($manifest.files)
$expectedRecordCount = $manifestRecords.Count
$expectedComponentCount = Get-LicenseComponentGroupCount -Records $manifestRecords

$generator = Join-Path $projectRootResolved 'tools\New-ReleaseSbom.ps1'
$verifier = Join-Path $projectRootResolved 'tools\Test-ReleaseSbom.ps1'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("connector-sbom-test-{0}" -f [guid]::NewGuid().ToString('N'))
$first = Join-Path $tempRoot 'first.json'
$second = Join-Path $tempRoot 'second.json'

New-Item -ItemType Directory -Path $tempRoot | Out-Null
try {
    & $generator -OutputPath $first -ProjectRoot $projectRootResolved
    & $generator -OutputPath $second -ProjectRoot $projectRootResolved

    $firstHash = (Get-FileHash -LiteralPath $first -Algorithm SHA256).Hash
    $secondHash = (Get-FileHash -LiteralPath $second -Algorithm SHA256).Hash
    Assert-Condition ($firstHash -eq $secondHash) 'Two unchanged-input SBOM generations were not byte-identical.'

    $generatedBytes = [IO.File]::ReadAllBytes($first)
    Assert-Condition (-not $generatedBytes.Contains([byte]13)) 'Generated SBOM must use LF-only line endings.'
    $sbomRelativePath = "docs/compliance/sbom/TheConnector-$version.cdx.json"
    $eolAttribute = (& git -C $projectRootResolved check-attr eol -- $sbomRelativePath | Out-String).Trim()
    Assert-Condition ($eolAttribute -eq "$sbomRelativePath`: eol: lf") "SBOM Git eol attribute must be lf; got '$eolAttribute'."

    & $verifier -SbomPath $first -ProjectRoot $projectRootResolved

    $sbom = Get-Content -LiteralPath $first -Raw | ConvertFrom-Json -DateKind String
    Assert-Condition ($sbom.bomFormat -eq 'CycloneDX') 'SBOM bomFormat must be CycloneDX.'
    Assert-Condition ($sbom.specVersion -eq '1.6') 'SBOM specVersion must be 1.6.'
    Assert-Condition ($sbom.metadata.component.version -eq $version) "SBOM metadata component must identify $($identity.release.sourceTag)."

    $licenseComponents = @($sbom.components | Where-Object {
        @($_.properties | Where-Object {
            $_.name -eq 'theconnector:source-kind' -and $_.value -eq 'license-manifest'
        }).Count -eq 1
    })
    Assert-Condition ($licenseComponents.Count -eq $expectedComponentCount) "Expected $expectedComponentCount license-manifest components; found $($licenseComponents.Count)."

    $recordPaths = @($licenseComponents.properties | Where-Object {
        $_.name -match '^theconnector:license-record:\d+:path$'
    } | Select-Object -ExpandProperty value)
    Assert-Condition ($recordPaths.Count -eq $expectedRecordCount) "Expected $expectedRecordCount preserved license records; found $($recordPaths.Count)."
    Assert-Condition (@($recordPaths | Sort-Object -Unique).Count -eq $expectedRecordCount) 'License record paths must be unique.'

    foreach ($key in @('connector', 'installer', 'fzconnector')) {
        $artifactName = [string]$identity.artifacts.$key.name
        Assert-Condition (@($sbom.components | Where-Object name -eq $artifactName).Count -eq 1) "Missing artifact component: $artifactName"
    }

    foreach ($dependencyRef in @(
        "theconnector:distribution:$version",
        "theconnector:file:connector:$($identity.artifacts.connector.version)",
        "theconnector:file:fzconnector:$($identity.artifacts.fzconnector.version)"
    )) {
        Assert-Condition (@($sbom.dependencies | Where-Object ref -eq $dependencyRef).Count -eq 1) "Missing dependency entry: $dependencyRef"
    }

    $tamperedComponent = Get-Content -LiteralPath $first -Raw | ConvertFrom-Json -DateKind String
    ($tamperedComponent.components | Where-Object name -eq 'FluentFTP').version = '0.0.0-test'
    $tamperedComponentPath = Join-Path $tempRoot 'tampered-component.json'
    Write-TestJson -Value $tamperedComponent -Path $tamperedComponentPath
    Assert-ScriptFails -ScriptPath $verifier -Arguments @(
        '-SbomPath', $tamperedComponentPath,
        '-ProjectRoot', $projectRootResolved
    ) -Label 'tampered component version'

    $tamperedHash = Get-Content -LiteralPath $first -Raw | ConvertFrom-Json -DateKind String
    ($tamperedHash.components | Where-Object name -eq ([string]$identity.artifacts.connector.name)).hashes[0].content = ('0' * 64)
    $tamperedHashPath = Join-Path $tempRoot 'tampered-hash.json'
    Write-TestJson -Value $tamperedHash -Path $tamperedHashPath
    Assert-ScriptFails -ScriptPath $verifier -Arguments @(
        '-SbomPath', $tamperedHashPath,
        '-ProjectRoot', $projectRootResolved
    ) -Label 'tampered artifact hash'
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

'Release SBOM tool contract passed.'
