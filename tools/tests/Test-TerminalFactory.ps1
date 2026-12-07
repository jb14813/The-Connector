[CmdletBinding()]
param([switch]$Race)
$ErrorActionPreference = 'Stop'
$out = (Resolve-Path "$PSScriptRoot/../../artifacts/task5-adapter-fixture/core").Path
& "$PSScriptRoot/Build-TerminalNativePeer.ps1" -FixtureDllDirectory $out
if ($LASTEXITCODE -ne 0) { throw 'Imported peer build failed' }
dotnet build "$PSScriptRoot/TerminalLaunchHarness/TerminalLaunchHarness.csproj" -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Harness build failed' }
$harness = "$PSScriptRoot/TerminalLaunchHarness/bin/Release/net9.0-windows/ConnectorLaunchHarness.exe"
[IO.File]::WriteAllText("$harness.sha256", (Get-FileHash -LiteralPath $harness).Hash)
$modes = @('factory-unbound','factory-null','factory-rebind','factory-stopped-create','factory-stopped-start','factory-expired')
if ($Race) { $modes = @(1..8 | ForEach-Object { 'native-factory-race' }) }
foreach ($mode in $modes) {
    $fixture = Join-Path $out "$mode.exe"
    Copy-Item -LiteralPath "$out/expected.exe" -Destination $fixture -Force
    Copy-Item -LiteralPath "$out/expected.exe.sha256" -Destination "$fixture.sha256" -Force
    if (Test-Path -LiteralPath "$fixture.factory-result") { Remove-Item -LiteralPath "$fixture.factory-result" }
    if (Test-Path -LiteralPath "$fixture.race-result") { Remove-Item -LiteralPath "$fixture.race-result" }
    $json = & $harness $fixture
    if ($LASTEXITCODE -ne 0) { throw "Actual factory launch/cleanup failed: $mode" }
    $observed = $json | ConvertFrom-Json
    if ($Race) {
        if (!$observed.exited -or $null -ne $observed.failure -or $observed.preStopOpens -gt 3 -or
            !(Test-Path -LiteralPath "$fixture.race-result") -or (Get-Content -LiteralPath "$fixture.race-result" -Raw) -cne '0') { throw 'Concurrent native authority check failed' }
        "${mode}: $json"
        continue
    }
    if (!$observed.authenticated -or !$observed.exited -or $observed.authorizedOpenRequests -ne 0 -or
        !(Test-Path -LiteralPath "$fixture.factory-result") -or (Get-Content -LiteralPath "$fixture.factory-result" -Raw) -cne '0') { throw "Factory invariant failed: $mode" }
    "${mode}: $json"
}
if ($Race) { 'PASS: eight fresh-process concurrent native factory/Start/RequestOpen/Stop races; fixture-only trust.' }
else { 'PASS: six fresh-process actual DLL factory invariants, zero opens; fixture-only trust.' }
