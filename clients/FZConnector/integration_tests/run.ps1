[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $FzConnectorExe,

    [string] $DataDirectory = (Join-Path $PSScriptRoot '..\src\interface'),

    [string] $RuntimeDirectory = 'C:\msys64\mingw64\bin',

    [ValidateRange(1, 100)]
    [int] $StressIterations = 1
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$exactExecutable = [IO.Path]::GetFullPath($FzConnectorExe)
$exactDataDirectory = [IO.Path]::GetFullPath($DataDirectory)
$exactRuntimeDirectory = [IO.Path]::GetFullPath($RuntimeDirectory)
$testProject = Join-Path $PSScriptRoot 'FZConnector.IpcIntegrationTests\FZConnector.IpcIntegrationTests.csproj'
$nativeSource = Join-Path $PSScriptRoot 'native\pipe_message_accumulator_tests.cpp'
$nativeOutputDirectory = Join-Path $PSScriptRoot 'native\bin'
$nativeTest = Join-Path $nativeOutputDirectory 'pipe_message_accumulator_tests.exe'
$callbackGateSource = Join-Path $PSScriptRoot 'native\connector_callback_gate_tests.cpp'
$callbackGateTest = Join-Path $nativeOutputDirectory 'connector_callback_gate_tests.exe'
$compiler = Join-Path $exactRuntimeDirectory 'g++.exe'

if (-not (Test-Path -LiteralPath $exactExecutable -PathType Leaf)) {
    throw "FZConnector executable does not exist: $exactExecutable"
}
if (-not (Test-Path -LiteralPath $exactDataDirectory -PathType Container)) {
    throw "FZConnector data directory does not exist: $exactDataDirectory"
}
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "MinGW compiler does not exist: $compiler"
}

function Get-TestProcessIds {
    $ids = @()
    foreach ($candidate in @(Get-Process -Name 'fzconnector' -ErrorAction SilentlyContinue)) {
        try {
            if ($candidate.Path -ieq $exactExecutable) {
                $ids += $candidate.Id
            }
        }
        catch [InvalidOperationException], [ComponentModel.Win32Exception] {
            # The process exited or became unavailable between enumeration and inspection.
        }
        finally {
            $candidate.Dispose()
        }
    }
    return @($ids)
}

function Get-TestProfileRoots {
    return @(
        Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Directory -Filter 'fzconnector-ipc-integration-*' -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty FullName
    )
}

New-Item -ItemType Directory -Path $nativeOutputDirectory -Force | Out-Null

$baselineProcessIds = @(Get-TestProcessIds)
$baselineProfileRoots = @(Get-TestProfileRoots)
$oldPath = [Environment]::GetEnvironmentVariable('PATH')
$oldExecutable = [Environment]::GetEnvironmentVariable('FZCONNECTOR_TEST_EXE')
$oldDataDirectory = [Environment]::GetEnvironmentVariable('FZCONNECTOR_TEST_DATA_DIR')
$oldRuntimeDirectory = [Environment]::GetEnvironmentVariable('FZCONNECTOR_TEST_RUNTIME_DIR')
$runFailure = $null

try {
    $env:PATH = $exactRuntimeDirectory + [IO.Path]::PathSeparator + $oldPath

    & $compiler '-std=c++17' '-Wall' '-Wextra' '-Werror' $nativeSource '-o' $nativeTest
    if ($LASTEXITCODE -ne 0) {
        throw "Native accumulator test compilation failed with exit code $LASTEXITCODE."
    }

    & $nativeTest
    if ($LASTEXITCODE -ne 0) {
        throw "Native accumulator test failed with exit code $LASTEXITCODE."
    }

    & $compiler '-std=c++17' '-Wall' '-Wextra' '-Werror' $callbackGateSource '-o' $callbackGateTest
    if ($LASTEXITCODE -ne 0) {
        throw "Native callback-gate test compilation failed with exit code $LASTEXITCODE."
    }

    & $callbackGateTest
    if ($LASTEXITCODE -ne 0) {
        throw "Native callback-gate test failed with exit code $LASTEXITCODE."
    }

    $env:FZCONNECTOR_TEST_EXE = $exactExecutable
    $env:FZCONNECTOR_TEST_DATA_DIR = $exactDataDirectory
    $env:FZCONNECTOR_TEST_RUNTIME_DIR = $exactRuntimeDirectory

    for ($iteration = 1; $iteration -le $StressIterations; $iteration++) {
        Write-Host "Running FZConnector cross-process contracts ($iteration/$StressIterations)..."
        & dotnet test $testProject '-c' 'Release' '--nologo'
        if ($LASTEXITCODE -ne 0) {
            throw "Cross-process contract suite failed with exit code $LASTEXITCODE."
        }
    }
}
catch {
    $runFailure = $_
}
finally {
    $env:PATH = $oldPath
    $env:FZCONNECTOR_TEST_EXE = $oldExecutable
    $env:FZCONNECTOR_TEST_DATA_DIR = $oldDataDirectory
    $env:FZCONNECTOR_TEST_RUNTIME_DIR = $oldRuntimeDirectory
}

$newProcessIds = @(Get-TestProcessIds | Where-Object { $_ -notin $baselineProcessIds })
$newProfileRoots = @(Get-TestProfileRoots | Where-Object { $_ -notin $baselineProfileRoots })
if ($newProcessIds.Count -ne 0 -or $newProfileRoots.Count -ne 0) {
    $processText = $newProcessIds -join ', '
    $rootText = $newProfileRoots -join ', '
    throw "Integration-test residue detected. Process IDs=[$processText]; profile roots=[$rootText]"
}

if ($null -ne $runFailure) {
    throw $runFailure
}

Write-Host "FZConnector integration contracts passed against: $exactExecutable"
