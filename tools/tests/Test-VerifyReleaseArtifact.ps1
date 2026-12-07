[CmdletBinding()]
param(
    [string]$ProjectRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-CheckedPowerShell {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][bool]$ShouldSucceed,
        [Parameter(Mandatory)][string]$Label
    )

    $output = & pwsh -NoProfile @Arguments 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
    if ($ShouldSucceed -and $exitCode -ne 0) {
        throw "$Label failed unexpectedly:`n$output"
    }

    if (-not $ShouldSucceed -and $exitCode -eq 0) {
        throw "$Label succeeded unexpectedly:`n$output"
    }

    $output
}

function Find-SignTool {
    $command = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    return Get-ChildItem -LiteralPath $kitsRoot -Filter signtool.exe -Recurse -ErrorAction Stop |
        Where-Object { $_.FullName -match '[\\/]x64[\\/]signtool\.exe$' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

$projectRootResolved = [IO.Path]::GetFullPath($ProjectRoot)
. (Join-Path $projectRootResolved 'tools\ReleaseIdentity.ps1')
$identity = Get-ReleaseIdentity -Path (Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved)
$verifier = Join-Path $projectRootResolved 'tools\Verify-ReleaseArtifact.ps1'
# Each artifact's releasePath is relative to the project root.
$cases = @(
    foreach ($key in @('connector', 'installer', 'fzconnector')) {
        $artifact = $identity.artifacts.$key
        @{
            Path = Join-Path $projectRootResolved ([string]$artifact.releasePath).Replace('/', [IO.Path]::DirectorySeparatorChar)
            Version = [string]$artifact.version
            Sha256 = [string]$artifact.sha256
        }
    }
)

foreach ($case in $cases) {
    $result = Invoke-CheckedPowerShell -ShouldSucceed $true -Label $case.Path -Arguments @(
        '-File', $verifier,
        '-ArtifactPath', $case.Path,
        '-ExpectedVersion', $case.Version
    )

    foreach ($requiredValue in @('SignatureStatus', $case.Version, $case.Sha256)) {
        if (-not $result.Contains($requiredValue, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Verifier output omitted '$requiredValue' for $($case.Path)."
        }
    }
}

Invoke-CheckedPowerShell -ShouldSucceed $false -Label 'wrong version' -Arguments @(
    '-File', $verifier,
    '-ArtifactPath', $cases[0].Path,
    '-ExpectedVersion', '7.5.2.0'
) | Out-Null

$unsigned = Join-Path ([IO.Path]::GetTempPath()) ("connector-unsigned-{0}.exe" -f [guid]::NewGuid().ToString('N'))
try {
    Copy-Item -LiteralPath $cases[0].Path -Destination $unsigned
    $signTool = Find-SignTool
    & $signTool remove /s $unsigned | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "signtool could not create the unsigned test fixture; exit $LASTEXITCODE."
    }

    if ((Get-AuthenticodeSignature -LiteralPath $unsigned).Status -eq [Management.Automation.SignatureStatus]::Valid) {
        throw 'Unsigned test fixture unexpectedly retained a valid signature.'
    }

    Invoke-CheckedPowerShell -ShouldSucceed $false -Label 'unsigned artifact' -Arguments @(
        '-File', $verifier,
        '-ArtifactPath', $unsigned,
        '-ExpectedVersion', $cases[0].Version
    ) | Out-Null
}
finally {
    Remove-Item -LiteralPath $unsigned -Force -ErrorAction SilentlyContinue
}

'Release artifact verifier contract passed.'
