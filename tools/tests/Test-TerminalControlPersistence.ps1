[CmdletBinding()]
param([Parameter(Mandatory)][string]$EvidenceName)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$output = Join-Path $root 'artifacts/wt790/bin/x64/Release'
$log = Join-Path $root "artifacts/native-terminal-7.9.0/task5-tests/$EvidenceName.log"
if (Test-Path -LiteralPath $log) { throw 'Evidence log already exists' }
$controlFixturePreviousPath = $env:Path
Push-Location (Join-Path $output 'UnitTests_SettingsModel')
try {
    # Existing project-copied TE/PRI closure plus the strict imported DLL.
    # No recorded-trust fixture, authentication or UAP activation is involved.
    $env:Path = (Join-Path $output 'TerminalConnection') + ';' + $controlFixturePreviousPath
    & './TE.exe' (Join-Path $output 'UnitTests_Control/Control.Unit.Tests.dll') '/name:*ConnectorAutomaticBuffer*' 2>&1 | Tee-Object $log
    if ($LASTEXITCODE -ne 0) { throw "Native control persistence tests failed: $LASTEXITCODE" }
} finally {
    $env:Path = $controlFixturePreviousPath
    Pop-Location
}
