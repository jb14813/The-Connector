[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [Parameter(Mandatory)][string]$NativeSourceRoot,
    [string]$Name
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$nativeTestRepo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$nativeTestEvidence = [IO.Path]::GetFullPath($EvidenceDirectory)
$nativeTestArtifacts = [IO.Path]::GetFullPath((Join-Path $nativeTestRepo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
if (-not $nativeTestEvidence.StartsWith($nativeTestArtifacts, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Native test evidence must be below this checkout artifacts directory.'
}
if (Test-Path -LiteralPath $nativeTestEvidence) { throw 'Use a new native test evidence directory.' }
$nativeTestSource = [IO.Path]::GetFullPath($NativeSourceRoot)
$nativeTestHost = Join-Path $nativeTestSource 'bin/x64/Release/TestHostApp'
$nativeTestTe = Join-Path $nativeTestSource 'packages/Microsoft.Taef.10.93.240607003/build/Binaries/x64/TE.exe'
$nativeTestMarker = Join-Path $nativeTestHost 'ConnectorTestArtifactRoot.txt'
$nativeTestPreviousMarker = if (Test-Path -LiteralPath $nativeTestMarker) { [IO.File]::ReadAllBytes($nativeTestMarker) } else { $null }
New-Item -ItemType Directory -Path $nativeTestEvidence | Out-Null
$nativeTestUserData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TheConnector/Terminal'
function Get-NativeTestUserSnapshot {
    if (Test-Path -LiteralPath $nativeTestUserData) {
        Get-ChildItem -LiteralPath $nativeTestUserData -File -Recurse | Sort-Object FullName | ForEach-Object {
            [pscustomobject]@{ Path=$_.FullName; Length=$_.Length; Sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
        }
    }
}
$nativeTestBefore = @(Get-NativeTestUserSnapshot)
ConvertTo-Json -InputObject $nativeTestBefore | Set-Content -LiteralPath (Join-Path $nativeTestEvidence 'user-terminal-before.json')
$nativeTestExitCode = 1
try {
    [IO.File]::WriteAllText($nativeTestMarker, $nativeTestEvidence, [Text.UTF8Encoding]::new($false))
    $nativeTestArguments = @('./TerminalApp.LocalTests.dll')
    if ($Name) { $nativeTestArguments += "/name:$Name" }
    Push-Location $nativeTestHost
    try {
        & $nativeTestTe @nativeTestArguments 2>&1 | Tee-Object -FilePath (Join-Path $nativeTestEvidence 'native-ui.log')
        $nativeTestExitCode = $LASTEXITCODE
    } finally { Pop-Location }
} finally {
    if ($null -ne $nativeTestPreviousMarker) { [IO.File]::WriteAllBytes($nativeTestMarker, $nativeTestPreviousMarker) }
    elseif (Test-Path -LiteralPath $nativeTestMarker) { Remove-Item -LiteralPath $nativeTestMarker }
    $nativeTestAfter = @(Get-NativeTestUserSnapshot)
    ConvertTo-Json -InputObject $nativeTestAfter | Set-Content -LiteralPath (Join-Path $nativeTestEvidence 'user-terminal-after.json')
    if (($nativeTestBefore | ConvertTo-Json -Compress) -cne ($nativeTestAfter | ConvertTo-Json -Compress)) {
        throw 'Native tests changed real user terminal data; inspect the before/after evidence.'
    }
}
exit $nativeTestExitCode
