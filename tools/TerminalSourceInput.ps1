# Shared source-only archive boundary. No Git fallback is permitted here.
Set-StrictMode -Version Latest
function Assert-TerminalRelativePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path -match '[\\:|<>?"*\x00-\x1f]' -or $Path.StartsWith('/') -or
        @($Path.Split('/') | Where-Object { $_ -in @('','.','..') -or $_ -match '[ .]$|^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)' }).Count) {
        throw "Illegal source path: $Path"
    }
}
function Get-TerminalTreeDigest($Records) {
    $lines = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($record in $Records) { $lines.Add($record.path,"$($record.path)|$($record.length)|$($record.sha256.ToUpperInvariant())") }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($lines.Values -join "`n"))))
}
function Invoke-TerminalGitApply([string]$SourceRoot, [string]$PatchPath, [string]$LogPath, [switch]$ArchiveMode) {
    $savedCeiling = $env:GIT_CEILING_DIRECTORIES
    $savedGitDir = $env:GIT_DIR
    $savedWorkTree = $env:GIT_WORK_TREE
    try {
        # Patch identities are SHA256-LF. Normalize the checked-out text before
        # git parses it: CRLF empty context lines can otherwise be rejected.
        $normalizedPatch = [IO.Path]::GetFullPath($LogPath + '.lf.patch')
        $patchText = [IO.File]::ReadAllText($PatchPath).Replace("`r`n", "`n")
        [IO.File]::WriteAllText($normalizedPatch, $patchText, [Text.UTF8Encoding]::new($false))
        if ($ArchiveMode) {
            $env:GIT_CEILING_DIRECTORIES = (Split-Path ([IO.Path]::GetFullPath($SourceRoot)) -Parent).Replace('\','/')
            $env:GIT_DIR = $null; $env:GIT_WORK_TREE = $null
        }
        & git -C $SourceRoot apply --ignore-space-change --check $normalizedPatch 2>&1 | Tee-Object -FilePath $LogPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Patch check failed; see $LogPath" }
        & git -C $SourceRoot apply --ignore-space-change $normalizedPatch 2>&1 | Tee-Object -FilePath $LogPath -Append | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Patch apply failed; see $LogPath" }
    } finally { $env:GIT_CEILING_DIRECTORIES=$savedCeiling; $env:GIT_DIR=$savedGitDir; $env:GIT_WORK_TREE=$savedWorkTree }
}
function Assert-TerminalSourceTree([string]$SourceRoot, [int]$ExpectedFileCount, [string]$ExpectedTreeSha256, [string[]]$ExcludedPaths = @()) {
    $root = (Get-Item -LiteralPath $SourceRoot).FullName
    if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Source path is a reparse point.' }
    $records = [Collections.Generic.List[object]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($root,$item.FullName).Replace('\','/')
        Assert-TerminalRelativePath $relative
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Source path is a reparse point: $relative" }
        if ($item.PSIsContainer) { if ($item.Name -eq '.git') { throw 'Archive source contains Git metadata.' }; continue }
        if (-not $seen.Add($relative)) { throw "Duplicate source path: $relative" }
        if ($relative -in $ExcludedPaths) { throw "Archive contains excluded PE input: $relative" }
        $stream = [IO.File]::OpenRead($item.FullName)
        try { if ($stream.ReadByte() -eq 77 -and $stream.ReadByte() -eq 90) { throw "Archive contains PE input: $relative" } } finally { $stream.Dispose() }
        $records.Add([pscustomobject]@{path=$relative;length=$item.Length;sha256=(Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash})
    }
    if ($records.Count -ne $ExpectedFileCount) { throw "Terminal source file count mismatch: $($records.Count), expected $ExpectedFileCount" }
    $digest = Get-TerminalTreeDigest $records
    if ($digest -cne $ExpectedTreeSha256) { throw 'Terminal source tree digest mismatch.' }
    [pscustomobject]@{fileCount=$records.Count;treeSha256=$digest}
}
function Read-TerminalSourceManifest([string]$SourcePackageManifestPath) {
    $manifest = Get-Content -LiteralPath $SourcePackageManifestPath -Raw | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 2 -or $manifest.formatVersion -ne 2) { throw 'Source package must use schema/format 2.' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($record in $manifest.payload) {
        Assert-TerminalRelativePath $record.path
        if (-not $seen.Add($record.path)) { throw "Duplicate payload path: $($record.path)" }
        if ($record.length -lt 0 -or $record.sha256 -cnotmatch '^[A-F0-9]{64}$') { throw 'Malformed payload identity.' }
    }
    $manifest
}
function Assert-TerminalConnectorInput([string]$InputPath, [string]$ConnectorRoot, [string]$SourcePackageManifestPath) {
    $connector = [IO.Path]::GetFullPath($ConnectorRoot)
    $packageRoot = Split-Path ([IO.Path]::GetFullPath($SourcePackageManifestPath)) -Parent
    $expectedConnector = [IO.Path]::GetFullPath((Join-Path $packageRoot 'source/TheConnector'))
    if ($connector.TrimEnd('\','/') -ine $expectedConnector.TrimEnd('\','/')) { throw 'Connector root must be the manifest package source/TheConnector directory.' }
    foreach ($directory in @($packageRoot,(Join-Path $packageRoot 'source'),$connector)) {
        if ((Get-Item -LiteralPath $directory).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Connector root must be a physical package directory.' }
    }
    $inputFile = Get-Item -LiteralPath $InputPath
    $relative = [IO.Path]::GetRelativePath($connector,$inputFile.FullName).Replace('\','/')
    Assert-TerminalRelativePath $relative
    if ($inputFile.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Connector input path is a reparse point.' }
    $manifest = Read-TerminalSourceManifest $SourcePackageManifestPath
    $members = @($manifest.payload | Where-Object path -CEQ ('source/TheConnector/' + $relative))
    if ($members.Count -ne 1 -or $members[0].length -ne $inputFile.Length -or
        $members[0].sha256 -cne (Get-FileHash -LiteralPath $inputFile.FullName -Algorithm SHA256).Hash) { throw "Connector input differs from packaged payload: $relative" }
}
function Assert-TerminalPackages([string]$PackagesRoot, [string]$LockPath, [switch]$IncludeWpf) {
    $dependencyLock = Get-Content -LiteralPath $LockPath -Raw | ConvertFrom-Json
    if ($dependencyLock.schemaVersion -ne 1) { throw 'Unsupported native build package lock.' }
    foreach ($package in $dependencyLock.packages) {
        if ($package.scope -eq 'wpf' -and -not $IncludeWpf) { continue }
        Assert-TerminalRelativePath $package.path
        $path = Join-Path $PackagesRoot $package.path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Native package identity missing: $($package.id) $($package.version)" }
        $file = Get-Item -LiteralPath $path
        if ($file.Length -ne $package.length -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $package.sha256) {
            throw "Native package content identity mismatch: $($package.id) $($package.version)"
        }
        # A pinned nupkg does not authenticate loose headers, targets or binaries.
        # Compare installed payloads with its streams before either build uses them.
        Assert-TerminalRelativePath ($package.id + '/' + $package.version)
        $cacheRelative = $package.id.ToLowerInvariant() + '/' + $package.version.ToLowerInvariant()
        $cacheRoot = [IO.Path]::GetFullPath((Join-Path $PackagesRoot $cacheRelative))
        $legacyRoot = [IO.Path]::GetFullPath((Join-Path $PackagesRoot ($package.id + '.' + $package.version)))
        $roots = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        [void]$roots.Add((Split-Path $file.FullName -Parent))
        foreach ($candidate in @($cacheRoot,$legacyRoot)) { if (Test-Path -LiteralPath $candidate) { [void]$roots.Add($candidate) } }
        $zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
        try {
            $payload = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($entry in $zip.Entries) {
                # NuGet URI-decodes ZIP entry names (Castle.Core's license has %20).
                $relative = [Uri]::UnescapeDataString($entry.FullName).TrimEnd('/')
                Assert-TerminalRelativePath $relative
                if ($entry.FullName.EndsWith('/')) { continue }
                if ($payload.ContainsKey($relative)) { throw "Native package payload duplicate path: $relative" }
                $stream = $entry.Open()
                try { $sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
                finally { $stream.Dispose() }
                # Observed NuGet extraction omits only OPC container metadata and,
                # for packages.config ID.Version installs, the root package nuspec.
                # If these are installed, their bytes must still match the archive.
                $containerMetadata = $relative -in @('_rels/.rels','[Content_Types].xml') -or
                    $relative -match '^package/services/metadata/core-properties/[a-fA-F0-9]{32}\.psmdcp$'
                $payload.Add($relative,[pscustomobject]@{length=$entry.Length;sha256=$sha256;containerMetadata=$containerMetadata;
                    nuspec=($relative -ieq ($package.id + '.nuspec'))})
            }
            foreach ($root in $roots) {
                if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Native package payload root is a reparse point.' }
                $isGlobalCache = $root -ieq $cacheRoot
                $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
                $archiveName = $package.id + '.' + $package.version + '.nupkg'
                foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
                    $relative = [IO.Path]::GetRelativePath($root,$item.FullName).Replace('\','/')
                    Assert-TerminalRelativePath $relative
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Native package payload path is a reparse point: $relative" }
                    if ($item.PSIsContainer) { continue }
                    if (-not $seen.Add($relative)) { throw "Native package payload duplicate file: $relative" }
                    if ($relative -ieq $archiveName) {
                        if ($item.Length -ne $package.length -or (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -cne $package.sha256) {
                            throw "Native package alternate archive identity mismatch: $($package.id)"
                        }
                        continue
                    }
                    if ($isGlobalCache -and $relative -ieq ($archiveName + '.sha512')) {
                        $archiveStream = [IO.File]::OpenRead($file.FullName)
                        try { $expectedSha512 = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData($archiveStream)) }
                        finally { $archiveStream.Dispose() }
                        if ([IO.File]::ReadAllText($item.FullName).Trim() -cne $expectedSha512) { throw 'Native package generated SHA512 metadata differs from pinned archive.' }
                        continue
                    }
                    # Exact NuGet-generated restore bookkeeping, not a build input.
                    # Its contentHash is signature-normalized, not raw ZIP SHA512;
                    # no payload file or directory is exempted by this exception.
                    if ($isGlobalCache -and $relative -ceq '.nupkg.metadata') { continue }
                    if (-not $payload.ContainsKey($relative)) { throw "Native package payload extra file: $($package.id)/$relative" }
                    $expected = $payload[$relative]
                    if ($item.Length -ne $expected.length -or (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -cne $expected.sha256) {
                        throw "Native package payload mismatch: $($package.id)/$relative"
                    }
                }
                if (-not $seen.Contains($archiveName)) { throw "Native package alternate archive identity missing: $($package.id)" }
                foreach ($entry in $payload.GetEnumerator()) {
                    if ($entry.Value.containerMetadata -or ($entry.Value.nuspec -and -not $isGlobalCache)) { continue }
                    if (-not $seen.Contains($entry.Key)) { throw "Native package payload missing: $($package.id)/$($entry.Key)" }
                }
            }
        }
        finally { $zip.Dispose() }
    }
}
function Assert-TerminalArchiveInput([string]$SourceRoot, [string]$SourcePackageManifestPath, [string]$ConnectorRoot) {
    $manifest = Read-TerminalSourceManifest $SourcePackageManifestPath
    $lockPath = Join-Path $ConnectorRoot 'tools/native-terminal-app/source-archive.lock.json'
    Assert-TerminalConnectorInput $lockPath $ConnectorRoot $SourcePackageManifestPath
    $lock = Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
    if ($lock.repository -cne 'https://github.com/microsoft/terminal.git' -or $lock.tag -cne 'v1.24.11911.0' -or
        $lock.tagObject -cne '71e0178a4673a49f75f68689a30c5f6f43f57661' -or
        $lock.commit -cne '5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc' -or $lock.fileCount -ne 3615 -or
        $lock.treeSha256 -cne 'F5E4FE8959CF6CB1FF831BB78DA0E81C6CD42727ABE9A2A74F6C05262D61A8D7' -or
        (Get-TerminalTreeDigest $lock.exclusions) -cne '70FA3968A6FAD9709FB8CAE2BEE64DE974D7C187652215F1901CA344274DAFAD') {
        throw 'Terminal archive lock differs from independently measured pristine Git export.'
    }
    $runtimeLockPath = Join-Path $ConnectorRoot 'tools/native-terminal-app/source.lock.json'
    Assert-TerminalConnectorInput $runtimeLockPath $ConnectorRoot $SourcePackageManifestPath
    $runtimeLock = Get-Content -LiteralPath $runtimeLockPath -Raw | ConvertFrom-Json
    $terminal = $manifest.sources.terminal
    foreach ($field in @('repository','commit','tag','tagObject','fileCount','treeSha256')) {
        if ($terminal.$field -cne $lock.$field) { throw "Terminal archive identity mismatch: $field" }
    }
    if ($lock.schemaVersion -ne 1 -or $terminal.root -cne 'source/Terminal' -or
        $lock.repository -cne $runtimeLock.upstreamRepository -or $lock.commit -cne $runtimeLock.upstreamCommit -or
        $lock.tag -cne $runtimeLock.upstreamTag -or $lock.tagObject -cne $runtimeLock.upstreamTagObject) { throw 'Terminal archive identity differs from reviewed source lock.' }
    # Compare exclusion fields, not JSON property order. Source package validation
    # additionally anchors this packaged lock and all Connector inputs to Git.
    if (@($terminal.exclusions).Count -ne @($lock.exclusions).Count -or @($lock.exclusions).Count -ne 14) { throw 'Terminal exclusion count mismatch.' }
    foreach ($expected in $lock.exclusions) {
        Assert-TerminalRelativePath $expected.path
        $actual = @($terminal.exclusions | Where-Object path -CEQ $expected.path)
        if ($actual.Count -ne 1 -or $actual[0].length -ne $expected.length -or $actual[0].sha256 -cne $expected.sha256 -or
            $actual[0].reason -cne $expected.reason) { throw "Terminal exclusion identity mismatch: $($expected.path)" }
    }
    $payloadRecords = @($manifest.payload | Where-Object { $_.path.StartsWith('source/Terminal/',[StringComparison]::Ordinal) } | ForEach-Object {
        [pscustomobject]@{path=$_.path.Substring(16);length=$_.length;sha256=$_.sha256}
    })
    if ($payloadRecords.Count -ne $lock.fileCount -or (Get-TerminalTreeDigest $payloadRecords) -cne $lock.treeSha256) { throw 'Terminal payload digest differs from reviewed archive lock.' }
    $identity = Assert-TerminalSourceTree $SourceRoot $lock.fileCount $lock.treeSha256 @($lock.exclusions.path)
    [pscustomobject]@{mode='archive';commit=$lock.commit;tag=$lock.tag;tagObject=$lock.tagObject;fileCount=$identity.fileCount;treeSha256=$identity.treeSha256}
}
