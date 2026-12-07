[CmdletBinding()]
param([Parameter(Mandatory)][string]$EvidenceName)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$output = Join-Path $root 'artifacts/wt790/bin/x64/Release/UnitTests_SettingsModel'
$log = Join-Path $root "artifacts/native-terminal-7.9.0/task5-tests/$EvidenceName.log"
if (Test-Path -LiteralPath $log) { throw 'Evidence log already exists' }
# Use the project-produced, unmodified runner beside its real PRI closure.
# The package-tools runner uses a different ResourceManager main-map location.
Push-Location $output
try {
    & './TE.exe' './SettingsModel.Unit.Tests.dll' '/name:*Connector*Tests*' 2>&1 | Tee-Object $log
    if ($LASTEXITCODE -ne 0) { throw "Native model policy tests failed: $LASTEXITCODE" }
} finally { Pop-Location }
