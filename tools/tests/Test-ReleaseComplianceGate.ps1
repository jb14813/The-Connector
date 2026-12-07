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
    $output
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
        Files = $lines.Count
        Digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    }
}

$projectRootResolved = [IO.Path]::GetFullPath($ProjectRoot)
. (Join-Path $projectRootResolved 'tools\ReleaseIdentity.ps1')
$identity = Get-ReleaseIdentity -Path (Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved)
$gate = Join-Path $projectRootResolved 'tools\Test-ReleaseCompliance.ps1'
$stageRoot = Join-Path $projectRootResolved 'Testing_env\TheConnector'
$fzRoot = Join-Path $stageRoot 'fzconnector'

$beforeStage = Get-TreeManifestIdentity -Root $stageRoot
$beforeFz = Get-TreeManifestIdentity -Root $fzRoot

$gateOutput = & $gate -ProjectRoot $projectRootResolved 2>&1 | Out-String
$afterStage = Get-TreeManifestIdentity -Root $stageRoot
$afterFz = Get-TreeManifestIdentity -Root $fzRoot

Assert-Condition ($beforeStage.Files -eq $afterStage.Files -and $beforeStage.Digest -eq $afterStage.Digest) 'Compliance gate mutated the staged application tree.'
Assert-Condition ($beforeFz.Files -eq $afterFz.Files -and $beforeFz.Digest -eq $afterFz.Digest) 'Compliance gate mutated the FZConnector tree.'
Assert-Condition ($afterStage.Files -eq [int]$identity.stage.files -and $afterStage.Digest -eq $identity.stage.sha256) "Stage identity does not match $($identity.release.sourceTag) release evidence."
Assert-Condition ($afterFz.Files -eq [int]$identity.stage.fzconnectorFiles -and $afterFz.Digest -eq $identity.stage.fzconnectorSha256) "FZConnector identity does not match $($identity.release.sourceTag) release evidence."
Assert-Condition ($gateOutput.Contains('Release compliance gate passed.', [StringComparison]::Ordinal)) "Compliance gate omitted its success summary:`n$gateOutput"
Assert-Condition ($gateOutput -notmatch '(?i)(password|credential value|cookie value|private key|browser profile)') 'Compliance gate output contains a protected-data label.'

$controlsRoot = Join-Path ([IO.Path]::GetTempPath()) ("connector-source-controls-{0}" -f [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $controlsRoot | Out-Null
try {
    # Every control except SOURCE-USE-NOTICE.md, so the gate must fail on that one.
    $fixtureFiles = @(
        'DEVELOPING.md',
        'docs/superpowers/specs/2026-09-03-v7.5.3-internal-source-package-design.md',
        'docs/superpowers/plans/2026-09-03-v7.5.3-internal-source-package.md',
        'docs/compliance/source-package-readiness.md',
        'docs/compliance/release-identity.json',
        'tools/ReleaseIdentity.ps1',
        'tools/New-SourcePackage.ps1',
        'tools/Test-SourcePackage.ps1',
        'tools/tests/Test-SourcePackageTools.ps1'
    )
    foreach ($relative in $fixtureFiles) {
        $path = Join-Path $controlsRoot $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        [IO.File]::WriteAllText($path, "# source-package control fixture`n", [Text.UTF8Encoding]::new($false))
    }

    $missingControlOutput = Assert-ScriptFails -ScriptPath $gate -Arguments @(
        '-ProjectRoot', $projectRootResolved,
        '-SourcePackageControlsRoot', $controlsRoot
    ) -Label 'missing source-package use notice'
    Assert-Condition ($missingControlOutput.Contains('SOURCE-USE-NOTICE.md', [StringComparison]::Ordinal)) 'Source-control fixture did not fail for the intended missing SOURCE-USE-NOTICE.md control.'
}
finally {
    $controlsRootResolved = (Resolve-Path -LiteralPath $controlsRoot -ErrorAction SilentlyContinue).Path
    $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not [string]::IsNullOrWhiteSpace($controlsRootResolved) -and $controlsRootResolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $controlsRootResolved -Recurse -Force
    }
}

$emptyStage = Join-Path ([IO.Path]::GetTempPath()) ("connector-empty-stage-{0}" -f [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $emptyStage | Out-Null
try {
    Assert-ScriptFails -ScriptPath $gate -Arguments @(
        '-ProjectRoot', $projectRootResolved,
        '-StageRoot', $emptyStage
    ) -Label 'empty stage' | Out-Null
}
finally {
    $emptyStageResolved = (Resolve-Path -LiteralPath $emptyStage -ErrorAction SilentlyContinue).Path
    $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not [string]::IsNullOrWhiteSpace($emptyStageResolved) -and $emptyStageResolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $emptyStageResolved -Recurse -Force
    }
}

# A release record naming a different executable hash must stop the gate.
$wrongIdentityRoot = Join-Path ([IO.Path]::GetTempPath()) ("connector-wrong-identity-{0}" -f [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $wrongIdentityRoot | Out-Null
try {
    $wrongIdentity = Get-Content -LiteralPath (Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved) -Raw | ConvertFrom-Json -DateKind String
    $wrongIdentity.artifacts.connector.sha256 = '0' * 64
    $wrongIdentityPath = Join-Path $wrongIdentityRoot 'release-identity.json'
    [IO.File]::WriteAllText($wrongIdentityPath, ($wrongIdentity | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
    $wrongOutput = Assert-ScriptFails -ScriptPath $gate -Arguments @(
        '-ProjectRoot', $projectRootResolved,
        '-ReleaseIdentityPath', $wrongIdentityPath
    ) -Label 'wrong executable hash in the release record'
    Assert-Condition ($wrongOutput -match '(?i)SHA-256 mismatch') 'The wrong-hash release record did not fail for the executable hash.'
}
finally {
    Remove-Item -LiteralPath $wrongIdentityRoot -Recurse -Force -ErrorAction SilentlyContinue
}

'Release compliance gate contract passed.'
