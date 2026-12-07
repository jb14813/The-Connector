[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LogPath,
    [string]$ManifestPath
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ManifestPath)) { $ManifestPath = Join-Path $PSScriptRoot '../native-terminal-app/test-suite-applicability.json' }
$manifest = Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or $manifest.applicableMethods -isnot [array] -or $manifest.excludedMethods -isnot [array] -or
    [string]::IsNullOrWhiteSpace($manifest.scope) -or [string]::IsNullOrWhiteSpace($manifest.review)) {
    throw 'Invalid native suite applicability manifest schema'
}

# Ordinal keys prevent case changes or overlapping classifications from being hidden.
$inventory = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($name in $manifest.applicableMethods) {
    if ($name -isnot [string] -or [string]::IsNullOrWhiteSpace($name)) { throw 'Invalid applicable method name' }
    if ($inventory.ContainsKey($name)) { throw "Duplicate manifest method: $name" }
    $inventory.Add($name, 'applicable')
}
foreach ($entry in $manifest.excludedMethods) {
    if ($entry.name -isnot [string] -or [string]::IsNullOrWhiteSpace($entry.name) -or
        $entry.reason -isnot [string] -or [string]::IsNullOrWhiteSpace($entry.reason) -or
        $entry.source -isnot [string] -or [string]::IsNullOrWhiteSpace($entry.source) -or
        ($entry.sourceLine -isnot [int] -and $entry.sourceLine -isnot [long]) -or $entry.sourceLine -lt 1 -or
        $entry.classification -cne 'upstream-fixture-incompatible-with-connector-policy') {
        throw "Invalid individual exclusion evidence: $($entry.name)"
    }
    if ($inventory.ContainsKey($entry.name)) { throw "Duplicate manifest method: $($entry.name)" }
    $inventory.Add($entry.name, 'excluded')
}
foreach ($field in @('baselineTotal', 'baselinePassed', 'baselineFailed')) {
    if (($manifest.$field -isnot [int] -and $manifest.$field -isnot [long]) -or $manifest.$field -lt 0) { throw "Manifest counts are invalid: $field" }
}
if ($inventory.Count -eq 0 -or $manifest.baselineTotal -ne $inventory.Count -or
    $manifest.baselinePassed -ne $manifest.applicableMethods.Count -or $manifest.baselineFailed -ne $manifest.excludedMethods.Count) {
    throw 'Manifest counts do not match its unique classifications'
}

$results = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
$summaries = @()
foreach ($line in Get-Content -LiteralPath $LogPath) {
    if ($line -match '^\s*EndGroup:') {
        if ($line -notmatch '^\s*EndGroup: (.+) \[(Passed|Failed|Blocked|Not Run|Skipped)\]\s*$') { throw "Unsupported result: $line" }
        $name = $Matches[1]
        $outcome = $Matches[2]
        if ($results.ContainsKey($name)) { throw "Duplicate result: $name" }
        $results.Add($name, $outcome)
    }
    if ($line -match '^\s*Summary:') { $summaries += $line }
}
if ($summaries.Count -ne 1) { throw 'The unfiltered log must contain exactly one Summary' }
if ($summaries[0] -notmatch '^\s*Summary: Total=(\d+), Passed=(\d+), Failed=(\d+), Blocked=(\d+), Not Run=(\d+), Skipped=(\d+)\s*$') {
    throw 'Unsupported TAEF Summary format'
}
$summary = [ordered]@{ Total = [long]$Matches[1]; Passed = [long]$Matches[2]; Failed = [long]$Matches[3]; Blocked = [long]$Matches[4]; 'Not Run' = [long]$Matches[5]; Skipped = [long]$Matches[6] }
foreach ($name in $results.Keys) {
    if (-not $inventory.ContainsKey($name)) { throw "Unexpected method in unfiltered log: $name" }
}
foreach ($name in $inventory.Keys) {
    if (-not $results.ContainsKey($name)) { throw "Missing result in unfiltered log: $name" }
    if ($inventory[$name] -eq 'applicable' -and $results[$name] -cne 'Passed') { throw "Applicable method did not pass: $name [$($results[$name])]" }
    if ($inventory[$name] -eq 'excluded' -and $results[$name] -notin @('Passed', 'Failed')) {
        throw "Excluded method did not execute; policy review cannot excuse a blocked or skipped run: $name [$($results[$name])]"
    }
}
if ($summary.Total -ne $inventory.Count) { throw 'Summary counts do not match the manifest total' }
foreach ($outcome in @('Passed', 'Failed', 'Blocked', 'Not Run', 'Skipped')) {
    $actual = @($results.Values | Where-Object { $_ -ceq $outcome }).Count
    if ($summary[$outcome] -ne $actual) { throw "Summary counts do not match individual results: $outcome" }
}
$excluded = @(foreach ($entry in $manifest.excludedMethods) {
    [pscustomobject]@{ Name = $entry.name; Outcome = $results[$entry.name]; Reason = $entry.reason; Source = $entry.source; SourceLine = $entry.sourceLine }
})

# A successful validation is not a successful unmodified upstream suite.
[pscustomobject]@{
    Scope = $manifest.scope
    UnfilteredTotal = $summary.Total
    UnfilteredPassed = $summary.Passed
    UnfilteredFailed = $summary.Failed
    ReviewedExcluded = $excluded.Count
    ApplicableTotal = $manifest.applicableMethods.Count
    ApplicablePassed = $manifest.applicableMethods.Count
    ExcludedFailures = @($excluded | Where-Object Outcome -eq 'Failed').Count
    Result = "Applicable methods passed; unfiltered suite has $($summary.Failed) failures and $($excluded.Count) reviewed exclusions."
    ExcludedMethods = $excluded
}
