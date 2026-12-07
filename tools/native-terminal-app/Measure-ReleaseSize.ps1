[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineRoot,
    [Parameter(Mandatory)][string]$ReleaseRoot,
    [Parameter(Mandatory)][string]$OutputPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$BaselineRoot = (Get-Item -LiteralPath $BaselineRoot).FullName
$ReleaseRoot = (Get-Item -LiteralPath $ReleaseRoot).FullName
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $OutputPath) { throw 'Refusing to overwrite an existing measurement report.' }
foreach ($root in @($BaselineRoot,$ReleaseRoot)) {
    if ($OutputPath.StartsWith($root + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Measurement output must be outside both input payloads.' }
}
$parent = Split-Path $OutputPath -Parent
New-Item -ItemType Directory -Path $parent -Force | Out-Null
$isolated = Join-Path $parent ('measurement-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $isolated | Out-Null
function Get-Inventory([string]$root) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($root)
    while ($pending.Count -gt 0) {
        $directory = Get-Item -LiteralPath $pending.Pop() -Force
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse measurement root: $($directory.FullName)" }
        foreach ($item in Get-ChildItem -LiteralPath $directory.FullName -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse measurement entry: $($item.FullName)" }
            if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
            [pscustomobject]@{ path = [IO.Path]::GetRelativePath($root,$item.FullName).Replace('\','/'); fullPath = $item.FullName
                bytes = $item.Length; sha256 = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash }
        }
    }
}
function Measure-Partition([string]$label, [object[]]$files) {
    $copyRoot = Join-Path $isolated $label
    New-Item -ItemType Directory -Path $copyRoot | Out-Null
    $byPath = [Collections.Generic.SortedDictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($file in $files) { $byPath.Add($file.path,$file) }
    $zipPath = Join-Path $isolated ($label + '.zip')
    $zip = [IO.Compression.ZipFile]::Open($zipPath,[IO.Compression.ZipArchiveMode]::Create)
    [long]$total = 0
    try {
        foreach ($pair in $byPath.GetEnumerator()) {
            $file = $pair.Value
            $target = Join-Path $copyRoot $file.path
            New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
            Copy-Item -LiteralPath $file.fullPath -Destination $target
            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $file.sha256 -or (Get-Item -LiteralPath $target).Length -ne $file.bytes) { throw "Input changed while copying: $($file.path)" }
            $entry = $zip.CreateEntry($file.path,[IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $entry.ExternalAttributes = 0
            $inputStream = [IO.File]::OpenRead($target)
            $entryStream = $entry.Open()
            try { $inputStream.CopyTo($entryStream) } finally { $entryStream.Dispose(); $inputStream.Dispose() }
            $total += $file.bytes
        }
    }
    finally { $zip.Dispose() }
    return [ordered]@{ fileCount = $files.Count; rawBytes = $total; zipBytes = (Get-Item -LiteralPath $zipPath).Length
        zipSha256 = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash; zipPath = $zipPath
        largestContributors = @($files | Sort-Object @{Expression='bytes';Descending=$true},path | Select-Object -First 20 path,bytes,sha256) }
}
function Measure-Payload([string]$label,[string]$root) {
    $files = @(Get-Inventory $root)
    return [ordered]@{
        companion = Measure-Partition "$label-companion" @($files | Where-Object path -like 'terminal/*')
        appExcludingFz = Measure-Partition "$label-app-excluding-fz" @($files | Where-Object path -notlike 'fzconnector/*')
        complete = Measure-Partition "$label-complete" $files
    }
}
$result = [ordered]@{ schemaVersion = 1; baselineRoot = $BaselineRoot; releaseRoot = $ReleaseRoot
    zipPolicy = 'Ordinal path order, fixed 2000-01-01 UTC timestamps, Optimal deflate, isolated hash-verified copies; no input ZIP rewritten.'
    baseline = Measure-Payload 'baseline' $BaselineRoot
    release = Measure-Payload 'release' $ReleaseRoot }
$result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM
Write-Host "Recorded companion, app excluding FZ, and complete count/raw/ZIP bytes: $OutputPath"
$global:LASTEXITCODE = 0
