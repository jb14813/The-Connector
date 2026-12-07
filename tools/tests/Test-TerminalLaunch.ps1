[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/Build-TerminalNativePeer.ps1"
if ($LASTEXITCODE -ne 0) { throw 'Peer build failed' }
dotnet build "$PSScriptRoot/TerminalLaunchHarness/TerminalLaunchHarness.csproj" -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Harness build failed' }
$harness = "$PSScriptRoot/TerminalLaunchHarness/bin/Release/net9.0-windows/ConnectorLaunchHarness.exe"
[IO.File]::WriteAllText("$harness.sha256", (Get-FileHash -LiteralPath $harness).Hash)
$peer = (Resolve-Path "$PSScriptRoot/../../artifacts/task3-native-peer/expected.exe").Path
$results = @()
foreach ($mode in @('expected','extra-handle','wrong-peer','copied-arguments','closed-parent','wrong-server','wrong-launch','malformed','early-open','delayed-hello','handshake-exit','partial','no-connect','write-stall','native-partial','native-wrong-direction','ignore-close','idle')) {
    $fixture = Join-Path (Split-Path $peer -Parent) "$mode.exe"
    if ($mode -ne 'expected') { Copy-Item -LiteralPath $peer -Destination $fixture -Force; Copy-Item -LiteralPath "$peer.sha256" -Destination "$fixture.sha256" -Force }
    if (Test-Path -LiteralPath "$fixture.native-authorized") { throw 'ASSERT: stale forbidden native authorization evidence exists' }
    if (Test-Path -LiteralPath "$fixture.read-rejected") { Remove-Item -LiteralPath "$fixture.read-rejected" } # test-owned result marker only
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $result = & $harness $fixture | ConvertFrom-Json
    $watch.Stop()
    $success = $mode -in @('expected','extra-handle','write-stall','native-partial','native-wrong-direction','ignore-close','idle')
    $expectedFailure = $mode -eq 'write-stall' -and $result.failure -in @('OperationCanceledException','TaskCanceledException')
    if ($result.authenticated -ne $success -or -not $result.exited -or $result.authorizedOpenRequests -ne [int]$success -or ($success -and $result.failure -and -not $expectedFailure)) {
        throw "ASSERT: $mode authentication/cleanup: $($result | ConvertTo-Json -Compress)"
    }
    if ($mode -eq 'ignore-close' -and $watch.Elapsed.TotalSeconds -gt 6) { throw 'ASSERT: shutdown grace exceeded bound' }
    if (Test-Path -LiteralPath "$fixture.native-authorized") { throw "ASSERT: native client authorized $mode" }
    if ($result.extraHandleLeaked) { throw 'ASSERT: handle allowlist leaked an unrelated inheritable parent event' }
    if ($mode -eq 'write-stall' -and (-not $expectedFailure -or $watch.Elapsed.TotalSeconds -gt 8 -or $watch.Elapsed.TotalSeconds -lt 4.5)) { throw 'ASSERT: actual pipe write deadline failed' }
    if ($mode -in @('native-partial','native-wrong-direction') -and -not (Test-Path -LiteralPath "$fixture.read-rejected")) { throw 'ASSERT: actual native reader accepted malformed server input' }
    if ($mode -eq 'native-partial' -and ($watch.Elapsed.TotalSeconds -gt 8 -or $watch.Elapsed.TotalSeconds -lt 4.5)) { throw 'ASSERT: native partial-frame deadline failed' }
    $result | Add-Member mode $mode; $result | Add-Member seconds $watch.Elapsed.TotalSeconds
    $results += $result
    "PASS: $mode, authorized OpenRequests=$($result.authorizedOpenRequests), all fixture processes exited, $([Math]::Round($watch.Elapsed.TotalSeconds,2))s"
}
$results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path (Split-Path $peer -Parent) 'launch-results.json') -Encoding utf8NoBOM
'PASS: actual native client and adversarial peers; source-linked suspended launch/job/pipe/cleanup.'
