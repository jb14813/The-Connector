[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
& "$PSScriptRoot/Build-TerminalNativePeer.ps1"
dotnet build "$PSScriptRoot/TerminalLaunchHarness/TerminalLaunchHarness.csproj" -c Release --no-restore
if($LASTEXITCODE -ne 0){throw 'Cleanup harness build failed'}
$harness="$PSScriptRoot/TerminalLaunchHarness/bin/Release/net9.0-windows/ConnectorLaunchHarness.exe"
[IO.File]::WriteAllText("$harness.sha256",(Get-FileHash -LiteralPath $harness).Hash)
$peer=(Resolve-Path "$PSScriptRoot/../../artifacts/task3-native-peer/expected.exe").Path
foreach($mode in @('native-cleanup-return','native-cleanup-throw','native-cleanup-close-return','native-cleanup-close-throw')) {
    $fixture=Join-Path (Split-Path $peer -Parent) "$mode.exe"
    Copy-Item -LiteralPath $peer -Destination $fixture -Force
    Copy-Item -LiteralPath "$peer.sha256" -Destination "$fixture.sha256" -Force
    foreach($suffix in @('.scope-drained','.cleanup-result','.blocked','.canclose','.closed','.failure')) {
        if(Test-Path -LiteralPath ($fixture+$suffix)){Remove-Item -LiteralPath ($fixture+$suffix)}
    }
    & $harness $fixture
    if($LASTEXITCODE -ne 0){throw "Endpoint failure cleanup failed: $mode"}
}
