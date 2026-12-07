[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ConnectorSignerReference,

    [Parameter(Mandatory)]
    [string] $FzConnectorRoot,

    [Parameter(Mandatory)]
    [string] $FzConnectorExe,

    [Parameter(Mandatory)]
    [string] $FzDataDirectory,

    [string] $FzRuntimeDirectory = 'C:\msys64\mingw64\bin',

    [ValidateRange(1, 100)]
    [int] $ConnectorStressIterations = 5,

    [ValidateRange(1, 100)]
    [int] $FzStressIterations = 3,

    [string] $EvidencePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$connectorRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testProject = Join-Path $connectorRoot 'TheConnectorApp.Tests\TheConnectorApp.Tests.csproj'
$exactSignerReference = [IO.Path]::GetFullPath($ConnectorSignerReference)
$exactFzRoot = [IO.Path]::GetFullPath($FzConnectorRoot)
$exactFzExe = [IO.Path]::GetFullPath($FzConnectorExe)
$exactFzData = [IO.Path]::GetFullPath($FzDataDirectory)
$exactFzRuntime = [IO.Path]::GetFullPath($FzRuntimeDirectory)
$fzRunner = Join-Path $exactFzRoot 'integration_tests\run.ps1'
$startedUtc = [DateTime]::UtcNow

foreach ($requiredFile in @($testProject, $exactSignerReference, $exactFzExe, $fzRunner)) {
    if (-not (Test-Path -LiteralPath $requiredFile -PathType Leaf)) {
        throw "Required file does not exist: $requiredFile"
    }
}
foreach ($requiredDirectory in @($exactFzData, $exactFzRuntime)) {
    if (-not (Test-Path -LiteralPath $requiredDirectory -PathType Container)) {
        throw "Required directory does not exist: $requiredDirectory"
    }
}

function Get-ArtifactEvidence {
    param([Parameter(Mandatory)][string] $Path)

    $item = Get-Item -LiteralPath $Path
    $signature = Get-AuthenticodeSignature -FilePath $Path
    if ($signature.Status -ne [Management.Automation.SignatureStatus]::Valid) {
        throw "Authenticode signature is not valid for '$Path': $($signature.Status)"
    }
    if ($null -eq $signature.SignerCertificate -or [string]::IsNullOrWhiteSpace($signature.SignerCertificate.Subject)) {
        throw "Authenticode signer subject is missing for '$Path'."
    }

    return [pscustomobject]@{
        Path = $item.FullName
        Version = $item.VersionInfo.FileVersion
        Signer = $signature.SignerCertificate.Subject
        Thumbprint = $signature.SignerCertificate.Thumbprint
        Sha256 = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    }
}

function Get-SidecarProcesses {
    $results = @()
    foreach ($name in @('fzconnector')) {
        foreach ($candidate in @(Get-Process -Name $name -ErrorAction SilentlyContinue)) {
            try {
                $results += [pscustomobject]@{
                    Name = $candidate.ProcessName
                    Id = $candidate.Id
                    Path = $candidate.Path
                }
            }
            catch [InvalidOperationException], [ComponentModel.Win32Exception] {
                # Process exited between enumeration and inspection.
            }
            finally {
                $candidate.Dispose()
            }
        }
    }
    return @($results)
}

function Get-FzIntegrationRoots {
    return @(
        Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Directory -Filter 'fzconnector-ipc-integration-*' -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty FullName
    )
}

$referenceEvidence = Get-ArtifactEvidence -Path $exactSignerReference
$fzEvidence = Get-ArtifactEvidence -Path $exactFzExe
if (-not [string]::Equals($referenceEvidence.Signer, $fzEvidence.Signer, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Signer mismatch: '$($fzEvidence.Path)' is '$($fzEvidence.Signer)', expected '$($referenceEvidence.Signer)'."
}

$baselineProcesses = @(Get-SidecarProcesses)
if ($baselineProcesses.Count -ne 0) {
    $details = $baselineProcesses | ConvertTo-Json -Compress
    throw "Sidecar soak requires an idle machine and will not take ownership of existing processes: $details"
}
$baselineFzRoots = @(Get-FzIntegrationRoots)
$failure = $null

try {
    for ($iteration = 1; $iteration -le $ConnectorStressIterations; $iteration++) {
        Write-Host "Running multi-context isolation ($iteration/$ConnectorStressIterations)..."
        $testArguments = @(
            'test', $testProject,
            '-c', 'Release',
            '--no-restore',
            '--filter', 'FullyQualifiedName~MultiConnectionSoakTests',
            '--logger', 'console;verbosity=minimal'
        )
        & dotnet @testArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Multi-context isolation failed with exit code $LASTEXITCODE."
        }
    }

    $fzArguments = @{
        FzConnectorExe = $exactFzExe
        DataDirectory = $exactFzData
        RuntimeDirectory = $exactFzRuntime
        StressIterations = $FzStressIterations
    }
    & $fzRunner @fzArguments
    if ($LASTEXITCODE -ne 0) {
        throw "FZConnector integration runner failed with exit code $LASTEXITCODE."
    }
}
catch {
    $failure = $_
}

$residualProcesses = @(Get-SidecarProcesses)
$residualFzRoots = @(Get-FzIntegrationRoots | Where-Object { $_ -notin $baselineFzRoots })
if ($residualProcesses.Count -ne 0 -or $residualFzRoots.Count -ne 0) {
    $processText = $residualProcesses | ConvertTo-Json -Compress
    $rootText = $residualFzRoots -join ', '
    throw "Soak residue detected. Processes=$processText; FZ profile roots=[$rootText]"
}
if ($null -ne $failure) {
    throw $failure
}

$evidence = [pscustomobject]@{
    StartedUtc = $startedUtc.ToString('O')
    CompletedUtc = [DateTime]::UtcNow.ToString('O')
    ConnectorStressIterations = $ConnectorStressIterations
    TabsPerConnectorTest = 4
    ConnectCyclesPerConnectorTest = 3
    FzStressIterations = $FzStressIterations
    SignerReference = $referenceEvidence
    FzConnector = $fzEvidence
    ResidualSidecarProcesses = 0
    ResidualFzProfileRoots = 0
}
$json = $evidence | ConvertTo-Json -Depth 5
if (-not [string]::IsNullOrWhiteSpace($EvidencePath)) {
    $exactEvidencePath = [IO.Path]::GetFullPath($EvidencePath)
    $evidenceDirectory = [IO.Path]::GetDirectoryName($exactEvidencePath)
    if (-not [string]::IsNullOrWhiteSpace($evidenceDirectory)) {
        [void] [IO.Directory]::CreateDirectory($evidenceDirectory)
    }
    [IO.File]::WriteAllText($exactEvidencePath, $json + [Environment]::NewLine)
}

Write-Host $json
Write-Host 'Multi-connection and signed FZConnector soak passed with zero residue.'
