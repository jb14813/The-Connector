[CmdletBinding()]
param(
    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot),

    [string]$StageRoot,

    [string]$InstallerPath,

    [string]$SourcePackageControlsRoot,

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

function Assert-ArtifactIdentity {
    param(
        [Parameter(Mandatory)][string]$VerifierPath,
        [Parameter(Mandatory)][string]$ArtifactPath,
        [Parameter(Mandatory)][string]$ExpectedVersion,
        [Parameter(Mandatory)][string]$ExpectedSha256,
        [Parameter(Mandatory)][string]$Label
    )

    $verifierOutput = @(& $VerifierPath -ArtifactPath $ArtifactPath -ExpectedVersion $ExpectedVersion)
    $identityResults = @($verifierOutput | Where-Object {
        $null -ne $_.PSObject.Properties['Sha256']
    })
    Assert-Condition ($identityResults.Count -eq 1) "$Label verifier returned $($identityResults.Count) structured identity objects."
    $result = $identityResults[0]
    Assert-Condition ($result.Sha256 -eq $ExpectedSha256) "$Label SHA-256 mismatch: expected $ExpectedSha256, got $($result.Sha256)."
    Write-Output "Artifact verified: $Label $ExpectedVersion $ExpectedSha256"
}

function Get-VulnerablePackages {
    param([Parameter(Mandatory)][object]$Advisory)

    @(
        foreach ($project in @($Advisory.projects)) {
            $frameworks = $project.PSObject.Properties['frameworks']
            if ($null -eq $frameworks) {
                continue
            }

            foreach ($framework in @($frameworks.Value)) {
                foreach ($packageListName in @('topLevelPackages', 'transitivePackages')) {
                    $packageList = $framework.PSObject.Properties[$packageListName]
                    if ($null -eq $packageList) {
                        continue
                    }

                    foreach ($package in @($packageList.Value)) {
                        $vulnerabilities = $package.PSObject.Properties['vulnerabilities']
                        if ($null -ne $vulnerabilities -and @($vulnerabilities.Value).Count -gt 0) {
                            $package
                        }
                    }
                }
            }
        }
    )
}

$projectRootResolved = (Resolve-Path -LiteralPath $ProjectRoot -ErrorAction Stop).Path
if ([string]::IsNullOrWhiteSpace($SourcePackageControlsRoot)) {
    $SourcePackageControlsRoot = $projectRootResolved
}
$sourceControlsRootResolved = (Resolve-Path -LiteralPath $SourcePackageControlsRoot -ErrorAction Stop).Path
if ([string]::IsNullOrWhiteSpace($StageRoot)) {
    $StageRoot = Join-Path $projectRootResolved 'Testing_env\TheConnector'
}
if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
    $InstallerPath = Join-Path $projectRootResolved 'Testing_env\Installer.exe'
}
if ([string]::IsNullOrWhiteSpace($ReleaseIdentityPath)) {
    $ReleaseIdentityPath = Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved
}
$stageRootResolved = (Resolve-Path -LiteralPath $StageRoot -ErrorAction Stop).Path
$installerResolved = (Resolve-Path -LiteralPath $InstallerPath -ErrorAction Stop).Path

$sourcePackageControls = @(
    'DEVELOPING.md',
    'SOURCE-USE-NOTICE.md',
    'docs\superpowers\specs\2026-09-03-v7.5.3-internal-source-package-design.md',
    'docs\superpowers\plans\2026-09-03-v7.5.3-internal-source-package.md',
    'docs\compliance\source-package-readiness.md',
    'docs\compliance\release-identity.json',
    'tools\ReleaseIdentity.ps1',
    'tools\New-SourcePackage.ps1',
    'tools\Test-SourcePackage.ps1',
    'tools\tests\Test-SourcePackageTools.ps1'
)
foreach ($relative in $sourcePackageControls) {
    $controlPath = Join-Path $sourceControlsRootResolved $relative
    Assert-Condition (Test-Path -LiteralPath $controlPath -PathType Leaf) "Required source-package control is missing: $relative"
}
foreach ($relative in @('tools\ReleaseIdentity.ps1', 'tools\New-SourcePackage.ps1', 'tools\Test-SourcePackage.ps1', 'tools\tests\Test-SourcePackageTools.ps1')) {
    $tokens = $null
    $parseErrors = $null
    [Management.Automation.Language.Parser]::ParseFile((Join-Path $sourceControlsRootResolved $relative), [ref]$tokens, [ref]$parseErrors) | Out-Null
    Assert-Condition ($parseErrors.Count -eq 0) "Source-package control does not parse as PowerShell: $relative"
}

# Everything release-specific below comes from the reviewed identity record.
$identity = Get-ReleaseIdentity -Path $ReleaseIdentityPath
$version = [string]$identity.release.version
$fzSource = $identity.fzconnectorSource

$ignorePath = Join-Path $projectRootResolved '.gitignore'
Assert-Condition ((Get-Content -LiteralPath $ignorePath) -ccontains '/artifacts/') 'The source-package artifact root must remain ignored by /artifacts/.'
& git -C $projectRootResolved check-ignore --quiet -- 'artifacts/source/probe.zip'
Assert-Condition ($LASTEXITCODE -eq 0) 'Git does not ignore source-package artifact output.'
$trackedArtifacts = @(& git -C $projectRootResolved ls-files -- 'artifacts' 2>&1 | ForEach-Object { [string]$_ })
Assert-Condition ($LASTEXITCODE -eq 0) 'Could not inspect tracked source-package artifacts.'
Assert-Condition ($trackedArtifacts.Count -eq 0) "Generated source-package artifacts are tracked: $($trackedArtifacts -join ', ')"

$fzSourceRoot = 'C:\filezillabuild'
$fzSourceRootResolved = (Resolve-Path -LiteralPath $fzSourceRoot -ErrorAction Stop).Path
$fzOrigin = (& git -C $fzSourceRootResolved remote get-url origin 2>&1 | Out-String).Trim()
Assert-Condition ($LASTEXITCODE -eq 0) 'Could not read the FZConnector source origin.'
Assert-Condition ($fzOrigin -ceq $fzSource.remote) "Unexpected FZConnector source origin: $fzOrigin"
$fzCommit = (& git -C $fzSourceRootResolved rev-parse "$($fzSource.tag)^{}" 2>&1 | Out-String).Trim()
Assert-Condition ($LASTEXITCODE -eq 0) "Could not resolve FZConnector tag $($fzSource.tag)."
Assert-Condition ($fzCommit -ceq $fzSource.commit) "FZConnector $($fzSource.tag) moved unexpectedly: $fzCommit"
$fzTrackedPaths = @(& git -C $fzSourceRootResolved ls-tree -r --name-only $fzCommit 2>&1 | ForEach-Object { [string]$_ })
Assert-Condition ($LASTEXITCODE -eq 0) "Could not inventory FZConnector $($fzSource.tag)."
$fzExcludedPaths = @($fzTrackedPaths | Where-Object { $_ -match '(^|/)(bin|obj)/' })
$fzExcludedRoots = @($fzExcludedPaths | ForEach-Object { ($_ -split '/')[0..1] -join '/' } | Sort-Object -Unique -CaseSensitive)
Assert-Condition ($fzTrackedPaths.Count -eq [int]$fzSource.trackedFiles) "FZConnector tracked-source count changed: $($fzTrackedPaths.Count)"
Assert-Condition ($fzExcludedPaths.Count -eq [int]$fzSource.excludedFiles) "FZConnector fixed residue exclusion changed: $($fzExcludedPaths.Count)"
Assert-Condition (($fzExcludedRoots -join "`n") -ceq (@($fzSource.excludedRoots) -join "`n")) "FZConnector residue roots changed: $($fzExcludedRoots -join ', ')"
Assert-Condition (($fzTrackedPaths.Count - $fzExcludedPaths.Count) -eq [int]$fzSource.packagedFiles) "FZConnector packaged-source count is not $($fzSource.packagedFiles)."
Write-Output ("Source-package controls verified: documents/tools parse, artifacts ignored/untracked, FZConnector {0} = {1:N0}/{2}/{3:N0}." -f $fzSource.tag, [int]$fzSource.trackedFiles, [int]$fzSource.excludedFiles, [int]$fzSource.packagedFiles)

$projectPath = Join-Path $projectRootResolved 'TheConnectorApp\TheConnectorApp.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$versionValues = [ordered]@{
    AssemblyVersion = [string]$project.Project.PropertyGroup.AssemblyVersion
    FileVersion = [string]$project.Project.PropertyGroup.FileVersion
    Version = [string]$project.Project.PropertyGroup.Version
    AssemblyInformationalVersion = [string]$project.Project.PropertyGroup.AssemblyInformationalVersion
    InformationalVersion = [string]$project.Project.PropertyGroup.InformationalVersion
}
$expectedVersionValues = [ordered]@{
    AssemblyVersion = "$version.0"
    FileVersion = "$version.0"
    Version = $version
    AssemblyInformationalVersion = $version
    InformationalVersion = $version
}
foreach ($field in $expectedVersionValues.Keys) {
    Assert-Condition ($versionValues[$field] -eq $expectedVersionValues[$field]) "Project $field mismatch: expected $($expectedVersionValues[$field]), got $($versionValues[$field])."
}

$tagCommit = (& git -C $projectRootResolved rev-parse "$($identity.release.sourceTag)^{}" 2>&1 | Out-String).Trim()
Assert-Condition ($LASTEXITCODE -eq 0) "Could not resolve $($identity.release.sourceTag)."
Assert-Condition ($tagCommit -eq $identity.release.sourceCommit) "$($identity.release.sourceTag) moved unexpectedly: $tagCommit"
$origin = (& git -C $projectRootResolved remote get-url origin 2>&1 | Out-String).Trim()
Assert-Condition ($LASTEXITCODE -eq 0) 'Could not read Git origin.'
Assert-Condition ($origin -eq $identity.release.sourceUrl) "Unexpected Git origin: $origin"
Write-Output "Source identity verified: $($identity.release.sourceTag) / $($identity.release.sourceCommit)"

& (Join-Path $projectRootResolved 'tools\Test-LicenseBundle.ps1') `
    -ProjectRoot $projectRootResolved `
    -PublishPath $stageRootResolved | Out-Null
$licenseManifest = Get-Content -LiteralPath (Join-Path $projectRootResolved 'TheConnectorApp\Licenses\manifest.json') -Raw | ConvertFrom-Json
$licenseRecords = @($licenseManifest.files)
Write-Output ("License bundle verified: {0} records / {1} component-version identities." -f $licenseRecords.Count, (Get-LicenseComponentGroupCount -Records $licenseRecords))

$artifactVerifier = Join-Path $projectRootResolved 'tools\Verify-ReleaseArtifact.ps1'
Assert-ArtifactIdentity `
    -VerifierPath $artifactVerifier `
    -ArtifactPath (Join-Path $stageRootResolved ([IO.Path]::GetFileName([string]$identity.artifacts.connector.releasePath))) `
    -ExpectedVersion ([string]$identity.artifacts.connector.version) `
    -ExpectedSha256 ([string]$identity.artifacts.connector.sha256) `
    -Label ([IO.Path]::GetFileName([string]$identity.artifacts.connector.releasePath))
Assert-ArtifactIdentity `
    -VerifierPath $artifactVerifier `
    -ArtifactPath $installerResolved `
    -ExpectedVersion ([string]$identity.artifacts.installer.version) `
    -ExpectedSha256 ([string]$identity.artifacts.installer.sha256) `
    -Label 'Installer.exe'
Assert-ArtifactIdentity `
    -VerifierPath $artifactVerifier `
    -ArtifactPath (Join-Path $stageRootResolved 'fzconnector\fzconnector.exe') `
    -ExpectedVersion ([string]$identity.artifacts.fzconnector.version) `
    -ExpectedSha256 ([string]$identity.artifacts.fzconnector.sha256) `
    -Label 'fzconnector.exe'

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("connector-compliance-{0}" -f [guid]::NewGuid().ToString('N'))
$tempRootResolved = $null
New-Item -ItemType Directory -Path $tempRoot | Out-Null
try {
    $tempRootResolved = (Resolve-Path -LiteralPath $tempRoot -ErrorAction Stop).Path
    $sbomName = "TheConnector-$version.cdx.json"
    $temporarySbom = Join-Path $tempRootResolved $sbomName
    $checkedSbom = Join-Path $projectRootResolved "docs\compliance\sbom\$sbomName"
    & (Join-Path $projectRootResolved 'tools\New-ReleaseSbom.ps1') `
        -OutputPath $temporarySbom `
        -ProjectRoot $projectRootResolved `
        -StageRoot $stageRootResolved `
        -InstallerPath $installerResolved `
        -ReleaseIdentityPath $ReleaseIdentityPath | Out-Null

    $temporaryBytes = [IO.File]::ReadAllBytes($temporarySbom)
    $checkedBytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $checkedSbom))
    $bytesEqual = $temporaryBytes.Length -eq $checkedBytes.Length -and
        [Convert]::ToBase64String($temporaryBytes) -ceq [Convert]::ToBase64String($checkedBytes)
    Assert-Condition $bytesEqual 'Checked-in SBOM does not match deterministic generation.'

    $sbomResult = & (Join-Path $projectRootResolved 'tools\Test-ReleaseSbom.ps1') `
        -SbomPath $checkedSbom `
        -ProjectRoot $projectRootResolved `
        -StageRoot $stageRootResolved `
        -InstallerPath $installerResolved `
        -ReleaseIdentityPath $ReleaseIdentityPath
    Write-Output "SBOM verified: $($sbomResult.Sha256) / $($sbomResult.LicenseComponents) components / $($sbomResult.LicenseRecords) records."
}
finally {
    $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not [string]::IsNullOrWhiteSpace($tempRootResolved) -and $tempRootResolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $tempRootResolved -Recurse -Force
    }
}

$advisoryJson = & dotnet list $projectPath package --vulnerable --include-transitive --format json 2>&1
Assert-Condition ($LASTEXITCODE -eq 0) "NuGet vulnerability query failed:`n$($advisoryJson -join [Environment]::NewLine)"
$advisory = ($advisoryJson -join [Environment]::NewLine) | ConvertFrom-Json
$vulnerable = @(Get-VulnerablePackages -Advisory $advisory)
if ($vulnerable.Count -ne 0) {
    throw "NuGet reported vulnerable production packages: $($vulnerable.id -join ', ')"
}
Write-Output 'NuGet advisory query verified: no vulnerable production package reported by configured sources.'

Write-Output 'Release compliance gate passed.'
