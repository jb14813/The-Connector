[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$ArtifactPath,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$ExpectedVersion,

    [ValidateNotNullOrEmpty()]
    [string]$ExpectedSignerSubject = 'CN="The Connector Project", O="The Connector Project", L=Rochester, S=New York, C=US',

    [string]$SignToolPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-FourPartVersion {
    param([Parameter(Mandatory)][version]$Version)

    [version]::new(
        $Version.Major,
        $Version.Minor,
        $(if ($Version.Build -ge 0) { $Version.Build } else { 0 }),
        $(if ($Version.Revision -ge 0) { $Version.Revision } else { 0 }))
}

function Find-SignTool {
    $command = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path -LiteralPath $kitsRoot -PathType Container)) {
        return $null
    }

    Get-ChildItem -LiteralPath $kitsRoot -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '[\\/]x64[\\/]signtool\.exe$' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

$resolvedArtifact = (Resolve-Path -LiteralPath $ArtifactPath -ErrorAction Stop).Path
if (-not (Test-Path -LiteralPath $resolvedArtifact -PathType Leaf)) {
    throw "Release artifact is not a file: $resolvedArtifact"
}

$expected = ConvertTo-FourPartVersion ([version]$ExpectedVersion)
$item = Get-Item -LiteralPath $resolvedArtifact
$actual = ConvertTo-FourPartVersion $item.VersionInfo.FileVersionRaw
if ($actual -ne $expected) {
    throw "Release artifact version mismatch. Expected $expected, got $actual."
}

$signature = Get-AuthenticodeSignature -LiteralPath $resolvedArtifact
if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
    throw "Authenticode signature is not valid: $($signature.Status)."
}

$certificate = $signature.SignerCertificate
if ($null -eq $certificate) {
    throw 'Authenticode signature has no signer certificate.'
}
if (-not [StringComparer]::Ordinal.Equals($certificate.Subject, $ExpectedSignerSubject)) {
    throw "Unexpected signer subject: $($certificate.Subject)"
}

$now = Get-Date
if ($now -lt $certificate.NotBefore -or $now -gt $certificate.NotAfter) {
    throw "Signing certificate is not currently valid: $($certificate.NotBefore.ToString('o')) through $($certificate.NotAfter.ToString('o'))."
}
if ($null -eq $signature.TimeStamperCertificate) {
    throw 'Authenticode signature has no timestamp certificate.'
}

if ([string]::IsNullOrWhiteSpace($SignToolPath)) {
    $SignToolPath = Find-SignTool
}
if ([string]::IsNullOrWhiteSpace($SignToolPath) -or -not (Test-Path -LiteralPath $SignToolPath -PathType Leaf)) {
    throw 'Windows signtool.exe was not found. Install the Windows SDK or pass -SignToolPath.'
}

& $SignToolPath verify /pa /q $resolvedArtifact
if ($LASTEXITCODE -ne 0) {
    throw "signtool verification failed with exit code $LASTEXITCODE."
}

[pscustomobject]@{
    ArtifactPath = $resolvedArtifact
    FileVersion = $actual.ToString()
    Sha256 = (Get-FileHash -LiteralPath $resolvedArtifact -Algorithm SHA256).Hash
    SignatureStatus = $signature.Status.ToString()
    SignerSubject = $certificate.Subject
    SignerThumbprint = $certificate.Thumbprint
    SignerNotBefore = $certificate.NotBefore.ToUniversalTime().ToString('o')
    SignerNotAfter = $certificate.NotAfter.ToUniversalTime().ToString('o')
    TimestampSubject = $signature.TimeStamperCertificate.Subject
    SignToolPath = $SignToolPath
}
