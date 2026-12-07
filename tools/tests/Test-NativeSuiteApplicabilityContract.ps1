[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$validator = Join-Path $PSScriptRoot 'Test-NativeSuiteApplicability.ps1'
if (-not (Test-Path -LiteralPath $validator -PathType Leaf)) { throw 'Native suite applicability validator is missing' }
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('ConnectorSuiteContract-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$manifestPath = Join-Path $fixtureRoot 'manifest.json'
$logPath = Join-Path $fixtureRoot 'tests.log'
$script:passed = 0
function New-Manifest {
    return [pscustomobject]@{
        schemaVersion = 1; scope = 'Fixture.dll'; review = 'docs/review.md'
        baselineTotal = 2; baselinePassed = 1; baselineFailed = 1
        applicableMethods = @('Fixture::Retained')
        excludedMethods = @([pscustomobject]@{
            name = 'Fixture::Upstream'; source = 'src/Fixture.cpp'; sourceLine = 12
            classification = 'upstream-fixture-incompatible-with-connector-policy'
            reason = 'Expects arbitrary profiles; the reviewed product has one fixed profile.'
        })
    }
}
function New-Log([string]$status = 'Passed') {
    $counts = @{ Passed = 0; Failed = 1; Blocked = 0; 'Not Run' = 0; Skipped = 0 }
    $counts[$status]++
    return @(
        "EndGroup: Fixture::Retained [$status]"
        'EndGroup: Fixture::Upstream [Failed]'
        ('Summary: Total=2, Passed={0}, Failed={1}, Blocked={2}, Not Run={3}, Skipped={4}' -f $counts.Passed, $counts.Failed, $counts.Blocked, $counts['Not Run'], $counts.Skipped)
    ) -join [Environment]::NewLine
}
function Invoke-Case([string]$name, $manifest, [string]$log, [string]$expectedError = '') {
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    [IO.File]::WriteAllText($logPath, $log)
    $failure = $null
    $result = $null
    try { $result = & $validator -ManifestPath $manifestPath -LogPath $logPath } catch { $failure = $_.Exception.Message }
    if ($expectedError) {
        if (-not $failure -or $failure -notlike "*$expectedError*") { throw "$name expected '$expectedError', got '$failure'" }
    } else {
        if ($failure) { throw "$name unexpectedly failed: $failure" }
        if ($result.UnfilteredTotal -ne 2 -or $result.UnfilteredFailed -ne 1 -or $result.ReviewedExcluded -ne 1 -or $result.ApplicablePassed -ne 1) { throw "$name returned incorrect counts" }
        if ($result.ExcludedMethods[0].Name -cne 'Fixture::Upstream' -or $result.ExcludedMethods[0].Outcome -cne 'Failed') { throw "$name omitted the individual exclusion" }
    }
    $script:passed++
    "PASS $name"
}
try {
    Invoke-Case 'Complete inventory preserves the unfiltered failure count' (New-Manifest) (New-Log)
    Invoke-Case 'New method is rejected' (New-Manifest) ((New-Log).Replace('Fixture::Upstream', 'Fixture::New')) 'Unexpected method'
    Invoke-Case 'Duplicate result is rejected' (New-Manifest) ((New-Log) + "`nEndGroup: Fixture::Retained [Passed]") 'Duplicate result'
    Invoke-Case 'Missing result is rejected' (New-Manifest) ((New-Log).Replace('EndGroup: Fixture::Upstream [Failed]', '')) 'Missing result'
    foreach ($status in @('Failed', 'Blocked', 'Skipped', 'Not Run')) {
        Invoke-Case "Applicable $status is rejected" (New-Manifest) (New-Log $status) 'Applicable method did not pass'
    }
    Invoke-Case 'Summary mismatch is rejected' (New-Manifest) ((New-Log).Replace('Total=2', 'Total=3')) 'Summary counts'
    Invoke-Case 'Missing summary is rejected' (New-Manifest) 'EndGroup: Fixture::Retained [Passed]' 'exactly one Summary'
    Invoke-Case 'Multiple summaries are rejected' (New-Manifest) ((New-Log) + "`nSummary: Total=2, Passed=1, Failed=1, Blocked=0, Not Run=0, Skipped=0") 'exactly one Summary'
    Invoke-Case 'Unknown result syntax is rejected' (New-Manifest) ((New-Log).Replace('[Passed]', '[Aborted]')) 'Unsupported result'
    $manifest = New-Manifest; $manifest.applicableMethods += 'Fixture::Upstream'
    Invoke-Case 'Overlapping classifications are rejected' $manifest (New-Log) 'Duplicate manifest method'
    $manifest = New-Manifest; $manifest.excludedMethods[0].reason = ' '
    Invoke-Case 'Missing individual reason is rejected' $manifest (New-Log) 'exclusion evidence'
    $manifest = New-Manifest; $manifest.excludedMethods[0].sourceLine = 0
    Invoke-Case 'Missing source evidence is rejected' $manifest (New-Log) 'exclusion evidence'
    $manifest = New-Manifest; $manifest.excludedMethods[0].classification = 'unreviewed'
    Invoke-Case 'Unknown exclusion classification is rejected' $manifest (New-Log) 'exclusion evidence'
    $manifest = New-Manifest; $manifest.baselineTotal = 3
    Invoke-Case 'Manifest inventory total mismatch is rejected' $manifest (New-Log) 'Manifest counts'
    Invoke-Case 'Case-altered method is not the reviewed method' (New-Manifest) ((New-Log).Replace('Fixture::Retained', 'Fixture::retained')) 'Unexpected method'
    "Native suite applicability contract: $script:passed passed"
} finally {
    $resolved = [IO.Path]::GetFullPath($fixtureRoot)
    $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\ConnectorSuiteContract-'
    if (-not $resolved.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing cleanup outside contract fixture root' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
