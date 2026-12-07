[CmdletBinding()]
param([ValidateSet('native-stalls','native-cancel-late')][string[]]$Modes = @('native-stalls'))
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/Build-TerminalNativePeer.ps1"
dotnet build "$PSScriptRoot/TerminalLaunchHarness/TerminalLaunchHarness.csproj" -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Harness build failed' }
$harness = "$PSScriptRoot/TerminalLaunchHarness/bin/Release/net9.0-windows/ConnectorLaunchHarness.exe"
[IO.File]::WriteAllText("$harness.sha256", (Get-FileHash -LiteralPath $harness).Hash)
$peer = (Resolve-Path "$PSScriptRoot/../../artifacts/task3-native-peer/expected.exe").Path
foreach ($mode in $Modes) {
    $fixture = Join-Path (Split-Path $peer -Parent) "$mode.exe"
    Copy-Item -LiteralPath $peer -Destination $fixture -Force
    Copy-Item -LiteralPath "$peer.sha256" -Destination "$fixture.sha256" -Force
    foreach ($suffix in @('.stall-result','.cancel','.cancel-result')) {
        if (Test-Path -LiteralPath ($fixture+$suffix)) { Remove-Item -LiteralPath ($fixture+$suffix) }
    }
    & $harness $fixture
    if ($LASTEXITCODE -ne 0) { throw "Native endpoint lifecycle fixture failed: $mode" }
}
