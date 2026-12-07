[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$ResultsRoot,

    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'

$workspaceRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testProject = Join-Path $workspaceRoot 'TheConnectorApp.Tests\TheConnectorApp.Tests.csproj'

if ([string]::IsNullOrWhiteSpace($ResultsRoot)) {
    $ResultsRoot = Join-Path $workspaceRoot 'TheConnectorApp.Tests\TestResults'
}
elseif (-not [System.IO.Path]::IsPathRooted($ResultsRoot)) {
    $ResultsRoot = Join-Path $workspaceRoot $ResultsRoot
}

$runId = '{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), ([guid]::NewGuid().ToString('N').Substring(0, 8))
$runDirectory = Join-Path ([System.IO.Path]::GetFullPath($ResultsRoot)) "coverage-$runId"
New-Item -ItemType Directory -Path $runDirectory -Force | Out-Null

$testArguments = @(
    'test'
    $testProject
    '--configuration'
    $Configuration
    '--results-directory'
    $runDirectory
    '--logger'
    'trx;LogFileName=test-results.trx'
    '--collect:Code Coverage;Format=Cobertura'
)

if ($NoRestore) {
    $testArguments += '--no-restore'
}

& dotnet @testArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet test failed with exit code $LASTEXITCODE."
}

$coverageReports = @(Get-ChildItem -Path $runDirectory -Recurse -File -Filter '*.cobertura.xml')
if ($coverageReports.Count -eq 0) {
    throw "Expected a Cobertura report under '$runDirectory', but none was produced."
}

# TRX logging copies collector attachments beneath its In folder. Prefer the
# collector-owned report so the duplicate does not make a healthy run fail.
$coverageReport = $coverageReports |
    Sort-Object @{ Expression = { $_.FullName -match '[\\/]In[\\/]' } }, @{ Expression = { $_.FullName.Length } } |
    Select-Object -First 1

$testReports = @(Get-ChildItem -Path $runDirectory -Recurse -File -Filter '*.trx')
if ($testReports.Count -ne 1) {
    throw "Expected one TRX report under '$runDirectory', but found $($testReports.Count)."
}

[xml]$coverage = Get-Content -Raw -LiteralPath $coverageReport.FullName
$productionPackage = @($coverage.coverage.packages.package) | Where-Object {
    $_.GetAttribute('name') -eq 'TheConnector'
} | Select-Object -First 1

if ($null -eq $productionPackage) {
    throw 'The coverage report does not contain the TheConnector production assembly.'
}

$productionLines = @($productionPackage.classes.class.lines.line)
if ($productionLines.Count -eq 0) {
    throw 'The coverage report contains no instrumented production lines.'
}

[xml]$testResults = Get-Content -Raw -LiteralPath $testReports[0].FullName
$counters = $testResults.TestRun.ResultSummary.Counters
if ($null -eq $counters) {
    throw 'The TRX report does not contain test counters.'
}

$lineRate = [double]$productionPackage.GetAttribute('line-rate')
$branchRate = [double]$productionPackage.GetAttribute('branch-rate')
$coveredLines = @($productionLines | Where-Object { [int]$_.GetAttribute('hits') -gt 0 }).Count

''
'The Connector test health:'
[pscustomobject]@{
    TotalTests = [int]$counters.total
    Passed = [int]$counters.passed
    Failed = [int]$counters.failed
    Skipped = [int]$counters.notExecuted
    ProductionLineCoverage = '{0:P2}' -f $lineRate
    ProductionBranchCoverage = '{0:P2}' -f $branchRate
    ProductionLinesCovered = $coveredLines
    ProductionLinesMeasured = $productionLines.Count
} | Format-List

"Cobertura report: $($coverageReport.FullName)"
"TRX report: $($testReports[0].FullName)"
