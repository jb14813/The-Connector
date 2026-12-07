[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RuntimeRoot,
    [Parameter(Mandatory)][string]$ManifestPath,
    [string]$PublisherImage
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert-PlainItem($item) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point rejected: $($item.FullName)" }
}
function Assert-PlainAncestors($item) {
    $current = $item
    while ($current) {
        Assert-PlainItem $current
        $current = if ($current -is [IO.DirectoryInfo]) { $current.Parent } else { $current.Directory }
    }
}
function Get-PeMachine([string]$path) {
    $stream = [IO.File]::OpenRead($path)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($stream.Length -lt 2 -or $reader.ReadUInt16() -ne 0x5a4d) { return 'none' }
        if ($stream.Length -lt 64) { throw "Truncated PE: $path" }
        $stream.Position = 0x3c
        $offset = $reader.ReadUInt32()
        if ($offset -gt $stream.Length - 6) { throw "Invalid PE offset: $path" }
        $stream.Position = $offset
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Invalid PE signature: $path" }
        switch ($reader.ReadUInt16()) {
            0x8664 { return 'x64' }
            0xaa64 { return 'arm64' }
            0x14c { return 'x86' }
            default { throw "Unsupported PE machine: $path" }
        }
    }
    finally { $reader.Dispose() }
}
$rootItem = Get-Item -LiteralPath $RuntimeRoot -Force
Assert-PlainAncestors $rootItem
if (-not $rootItem.PSIsContainer) { throw 'RuntimeRoot must be a directory.' }
$root = $rootItem.FullName.TrimEnd([IO.Path]::DirectorySeparatorChar)
$prefix = $root + [IO.Path]::DirectorySeparatorChar
$manifestItem = Get-Item -LiteralPath $ManifestPath -Force
Assert-PlainAncestors $manifestItem
$manifest = Get-Content -LiteralPath $manifestItem.FullName -Raw | ConvertFrom-Json -AsHashtable
if ($manifest.schemaVersion -eq 2) {
    if ([string]::IsNullOrWhiteSpace($PublisherImage)) { throw 'Schema2 verification requires the trusted publisher image; schema1 is audit-only.' }
    . "$PSScriptRoot/Load-TerminalTrust.ps1"
    [TheConnectorApp.NativeShell.Companion.ConnectorManifestBuild]::Verify($root, $manifestItem.FullName, (Resolve-Path -LiteralPath $PublisherImage).Path)
    Write-Host 'Verified exact schema2 runtime content and declared trust roles. Final signed-apphost anchor verification remains required.'
    $global:LASTEXITCODE = 0
    return
}
if (($manifest.schemaVersion -isnot [int] -and $manifest.schemaVersion -isnot [long]) -or $manifest.schemaVersion -ne 1) { throw 'Unsupported schemaVersion (expected integer 1).' }
if ($manifest.connectorVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw 'Invalid connectorVersion.' }
if ($manifest.upstreamCommit -cne '5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc') { throw 'Unapproved upstreamCommit.' }
if ($manifest.files -isnot [array] -or $manifest.files.Count -eq 0) { throw 'Expected a nonempty files array.' }
$declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$forbidden = '\.(pdb|lib|obj|ilk|exp|pch|ipch|binlog|zip|7z|tar|gz|nupkg|appx|msix|appxbundle|msixbundle)$'
foreach ($record in $manifest.files) {
    foreach ($required in @('path','bytes','sha256','machine','origin','signerIdentity','licenseStatus')) {
        if (-not $record.ContainsKey($required)) { throw "Missing file field: $required" }
    }
    $relative = $record.path
    if ($relative -isnot [string] -or [string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or
        $relative.Contains('\') -or $relative -match '[:\x00-\x1f]' -or $relative -match '(^|/)(\.|\.\.)(/|$)' -or
        $relative -match '(^|/)([^/]*[. ]|)(/|$)' -or $relative -match '(^|/)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|/|$)') {
        throw "Unsafe relative path: $relative"
    }
    if ($relative -match $forbidden) { throw "Build/symbol/archive payload rejected: $relative" }
    if (-not $declared.Add($relative)) { throw "Duplicate case-insensitive path: $relative" }
    $full = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escapes runtime: $relative" }
    if ($full.Equals($manifestItem.FullName, [StringComparison]::OrdinalIgnoreCase)) { throw 'Manifest must not inventory itself.' }
    $cursor = $root
    foreach ($part in ($relative -split '/')) {
        $cursor = Join-Path $cursor $part
        Assert-PlainItem (Get-Item -LiteralPath $cursor -Force)
    }
    $file = Get-Item -LiteralPath $full -Force
    if ($file.PSIsContainer) { throw "Manifest entry is not a file: $relative" }
    if ($record.bytes -isnot [long] -and $record.bytes -isnot [int]) { throw "Invalid byte length: $relative" }
    if ($record.bytes -lt 0 -or $file.Length -ne $record.bytes) { throw "Byte length mismatch: $relative" }
    if ($record.sha256 -notmatch '^[A-Fa-f0-9]{64}$' -or (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash -ne $record.sha256) { throw "SHA256 mismatch: $relative" }
    $machine = Get-PeMachine $full
    if ($machine -ne $record.machine -or $machine -notin @('none','x64') -or ($relative -match '\.(dll|exe)$' -and $machine -ne 'x64')) { throw "PE architecture mismatch: $relative (actual $machine, declared $($record.machine))" }
    foreach ($metadata in @('origin','licenseStatus','signerIdentity')) {
        if ($record[$metadata] -isnot [string] -or [string]::IsNullOrWhiteSpace($record[$metadata])) { throw "Empty provenance $metadata for $relative" }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $full
    $actualSigner = if ($signature.SignerCertificate) { 'sha1:' + $signature.SignerCertificate.Thumbprint } else { 'unsigned' }
    if ($record.signerIdentity -ne $actualSigner) { throw "Signer identity mismatch: $relative" }
}
$actual = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$pending = [Collections.Generic.Stack[string]]::new()
$pending.Push($root)
while ($pending.Count -gt 0) {
    foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
        Assert-PlainItem $item
        if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
        if ($item.FullName.Equals($manifestItem.FullName, [StringComparison]::OrdinalIgnoreCase)) { continue }
        $relative = [IO.Path]::GetRelativePath($root, $item.FullName).Replace('\','/')
        if (-not $declared.Contains($relative)) { throw "Extra runtime file: $relative" }
        if (-not $actual.Add($relative)) { throw "Duplicate filesystem path: $relative" }
    }
}
if ($actual.Count -ne $declared.Count) { throw 'Runtime inventory count mismatch.' }
Write-Host "Verified $($actual.Count) exact runtime files ($($manifest.connectorVersion), x64; schema1 audit-only, not launch authorization)."
$global:LASTEXITCODE = 0
