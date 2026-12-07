[CmdletBinding()]
param([ValidateSet('host-adapter-capacity-late-refusal','host-adapter-capacity-refusal','host-adapter-capacity-prestart','host-adapter-capacity-snapshot','host-coalescing','host-relaunch','host-blocked-writer','host-endpoint','host-endpoint-stream','host-endpoint-invalidate','host-endpoint-close','host-endpoint-eof','host-endpoint-read-error','host-endpoint-input-limit','host-adapter-identity-boundaries','host-adapter-identity','host-adapter-identity-read-error','host-adapter-close','host-adapter-state-close','host-adapter-eof','host-adapter-read-error','host-adapter-pending-cancel','host-adapter-invalidate','host-adapter-shared-stop','host-endpoint-open-allocation-0','host-endpoint-open-allocation-1','host-endpoint-open-allocation-2','host-endpoint-open-allocation-3','host-endpoint-open-allocation-4','host-endpoint-open-allocation-5','host-endpoint-open-allocation-6')]
    [string[]]$Modes = @('host-coalescing','host-relaunch','host-blocked-writer'))
$ErrorActionPreference = 'Stop'
$adapter = @($Modes | Where-Object { $_.StartsWith('host-adapter') }).Count -ne 0
if ($adapter -and @($Modes | Where-Object { -not $_.StartsWith('host-adapter') }).Count) { throw 'Run isolated adapter DLL modes separately' }
if ($adapter) { & "$PSScriptRoot/Build-TerminalNativePeer.ps1" -FixtureDllDirectory "$PSScriptRoot/../../artifacts/task5-adapter-fixture/core" }
else { & "$PSScriptRoot/Build-TerminalNativePeer.ps1" }
if ($LASTEXITCODE -ne 0) { throw 'Peer build failed' }
dotnet build "$PSScriptRoot/TerminalLaunchHarness/TerminalLaunchHarness.csproj" -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Harness build failed' }
$harness = "$PSScriptRoot/TerminalLaunchHarness/bin/Release/net9.0-windows/ConnectorLaunchHarness.exe"
[IO.File]::WriteAllText("$harness.sha256", (Get-FileHash -LiteralPath $harness).Hash)
$peer = (Resolve-Path "$PSScriptRoot/../../artifacts/task3-native-peer/expected.exe").Path
if ($adapter) { $peer = (Resolve-Path "$PSScriptRoot/../../artifacts/task5-adapter-fixture/core/expected.exe").Path }
foreach ($mode in $Modes) {
    $fixture = Join-Path (Split-Path $peer -Parent) "$mode.exe"
    Copy-Item -LiteralPath $peer -Destination $fixture -Force
    Copy-Item -LiteralPath "$peer.sha256" -Destination "$fixture.sha256" -Force
    foreach ($suffix in @('.capacity-local-end-consumed','.capacity-late-observed','.capacity-a-closed','.capacity-physical-held','.capacity-definitive-refusal','.capacity-refusal-observed','.capacity-physical-released','.capacity-read-retained','.capacity-routing','.capacity-held','.capacity-raced','.capacity-stale','.ready','.reason','.once','.output','.invalidated','.reopened','.phase','.other','.canclose','.release','.closed','.done','.ended','.parsed','.peer-module','.core-module','.accepted','.error','.state-blocked','.allocation','.allocations','.cancel','.released','.stop','.stop-entered','.stop-quiesced','.closed-observation','.callback-exited','.native-invalidated','.native-ended','.identity-reserved','.identity-live','.identity-ready','.identity-ended','.identity-retired','.identity-unavailable','.identity-stop','.identity-routing','.identity-issued','.identity-unreserved','.identity-reserved-closed','.identity-close-acked','.identity-output-ready','.identity-output-entered','.identity-notice-pending','.identity-connected-closed','.identity-connected-acked')) {
        $marker = $fixture + $suffix
        if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker } # exact test-owned markers only
    }
    & $harness $fixture
    if ($LASTEXITCODE -ne 0) { throw "Host scenario failed: $mode" }
}
'PASS: non-shipped recorded-trust host/broker/process fixtures; not production signed launch proof.'
