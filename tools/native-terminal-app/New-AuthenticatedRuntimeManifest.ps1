[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RuntimeRoot,
    [Parameter(Mandatory)][string]$PublisherImage,
    [Parameter(Mandatory)][string]$Version,
    [string]$Classification = "$PSScriptRoot/runtime-trust-roles.json"
)
$ErrorActionPreference = 'Stop'
$sourceLock = Get-Content -LiteralPath "$PSScriptRoot/source.lock.json" -Raw | ConvertFrom-Json
$reviewedClassification = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $sourceLock.trustClassification.input))
if ([IO.Path]::GetFullPath($Classification) -ieq $reviewedClassification) {
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($reviewedClassification).Replace("`r`n","`n"))))
    if ($hash -cne $sourceLock.trustClassification.sha256Lf) { throw 'Reviewed runtime trust classification changed.' }
}
. "$PSScriptRoot/Load-TerminalTrust.ps1"
[TheConnectorApp.NativeShell.Companion.ConnectorManifestBuild]::Build((Resolve-Path -LiteralPath $RuntimeRoot).Path, (Resolve-Path -LiteralPath $Classification).Path, $Version, (Resolve-Path -LiteralPath $PublisherImage).Path)
Write-Output 'Frozen schema2 terminal inventory; anchor final unsigned apphost, then sign and verify it. This is not a deployment approval.'
