[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$ProjectRoot,
    [string]$FzConnectorRoot,
    [switch]$RunBuildTest,
    # The reviewed release record. Defaults to the copy beside this verifier,
    # docs/compliance/release-identity.json, so a package cannot supply its own
    # expectations or exceptions.
    [string]$ReleaseIdentityPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseIdentity.ps1')

if ([string]::IsNullOrWhiteSpace($ReleaseIdentityPath)) {
    $ReleaseIdentityPath = Get-DefaultReleaseIdentityPath -ProjectRoot (Split-Path -Parent $PSScriptRoot)
}
$identity = Get-ReleaseIdentity -Path $ReleaseIdentityPath
$applicationVersion = [string]$identity.release.version
$packageRootName = "TheConnector-$applicationVersion-internal-source"
$packageRootPrefix = "$packageRootName/"
$connectorRemote = [string]$identity.release.sourceUrl
$fzSource = $identity.fzconnectorSource
$fzConnectorRemote = [string]$fzSource.remote
$fzConnectorTag = [string]$fzSource.tag
$fzConnectorCommit = [string]$fzSource.commit
$expectedFzTrackedFiles = [int]$fzSource.trackedFiles
$expectedFzExcludedFiles = [int]$fzSource.excludedFiles
$expectedFzPackagedFiles = [int]$fzSource.packagedFiles
$expectedFzExcludedRoots = [string[]]@($fzSource.excludedRoots)
$manualPath = "${packageRootPrefix}source/TheConnector/docs/The Connector User Manual.docx"
$expectedManualEntries = [int]$identity.sourcePackage.manualOoxmlEntries
$thirdPartySources = @($identity.sourcePackage.thirdPartySources)

# Executable content is allowed only at these exact entries with these exact
# hashes (DEC-SRC-002), and nested archives only for the third-party sources.
$pinnedBinaryHashes = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($binary in @($identity.sourcePackage.pinnedBinaries)) {
    $pinnedBinaryHashes.Add("${packageRootPrefix}source/TheConnector/$($binary.path)", [string]$binary.sha256)
}
$thirdPartyByEntry = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
foreach ($source in $thirdPartySources) {
    $thirdPartyByEntry.Add("$packageRootPrefix$($source.packagePath)", $source)
}

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Get-Sha256Bytes {
    param([Parameter(Mandatory)][AllowEmptyCollection()][byte[]]$Bytes)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))
}

function Get-StableHash {
    param([Parameter(Mandatory)][string]$Value)
    Get-Sha256Bytes -Bytes ([Text.Encoding]::UTF8.GetBytes($Value))
}

function Get-DeterministicSerial {
    param([Parameter(Mandatory)][string]$Identity)

    $hex = (Get-StableHash -Value $Identity).Substring(0, 32).ToLowerInvariant().ToCharArray()
    $hex[12] = '5'
    $hex[16] = '8'
    'urn:uuid:{0}-{1}-{2}-{3}-{4}' -f @(
        (-join $hex[0..7]),
        (-join $hex[8..11]),
        (-join $hex[12..15]),
        (-join $hex[16..19]),
        (-join $hex[20..31])
    )
}

function Get-OrdinalSortedStrings {
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Values)
    $result = [string[]]$Values.Clone()
    [Array]::Sort($result, [StringComparer]::Ordinal)
    $result
}

function Assert-ExactStringSet {
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Actual,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Expected,
        [Parameter(Mandatory)][string]$Label
    )

    $actualSorted = @(Get-OrdinalSortedStrings -Values $Actual)
    $expectedSorted = @(Get-OrdinalSortedStrings -Values $Expected)
    Assert-Condition (($actualSorted -join "`n") -ceq ($expectedSorted -join "`n")) "$Label does not match the required set."
}

function ConvertFrom-JsonBytes {
    param([Parameter(Mandatory)][byte[]]$Bytes, [Parameter(Mandatory)][string]$Label)

    try {
        $encoding = [Text.UTF8Encoding]::new($false, $true)
        $text = $encoding.GetString($Bytes)
        $text | ConvertFrom-Json -Depth 100
    }
    catch {
        throw "$Label is not valid UTF-8 JSON."
    }
}

function Get-ZipEntries {
    param([Parameter(Mandatory)][string]$Path)

    $records = [Collections.Generic.List[object]]::new()
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        Assert-Condition ($archive.Entries.Count -gt 0) 'Source package ZIP is empty.'
        Assert-Condition ($archive.Entries.Count -le 5000) 'Source package ZIP contains too many entries.'
        foreach ($entry in $archive.Entries) {
            Assert-Condition (-not $entry.FullName.EndsWith('/', [StringComparison]::Ordinal)) "Directory entries are not permitted in the source package: $($entry.FullName)"
            Assert-Condition ($entry.Length -le 268435456) "Source package entry exceeds the size limit: $($entry.FullName)"
            $stream = $entry.Open()
            $memory = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($memory)
                $bytes = $memory.ToArray()
            }
            finally {
                $memory.Dispose()
                $stream.Dispose()
            }
            Assert-Condition ($bytes.LongLength -eq $entry.Length) "Source package entry length changed while reading: $($entry.FullName)"
            $records.Add([pscustomobject]@{
                Path = $entry.FullName
                Length = [long]$entry.Length
                Bytes = $bytes
                Sha256 = Get-Sha256Bytes -Bytes $bytes
                Timestamp = $entry.LastWriteTime
            })
        }
    }
    finally {
        $archive.Dispose()
    }
    $records.ToArray()
}

function Assert-SafeEntryNames {
    param([Parameter(Mandatory)][object[]]$Entries)

    $exact = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $caseFolded = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $paths = [string[]]@($Entries | ForEach-Object Path)
    $sorted = @(Get-OrdinalSortedStrings -Values $paths)
    Assert-Condition (($paths -join "`n") -ceq ($sorted -join "`n")) 'Source package ZIP entries are not in ordinal path order.'

    $firstTimestamp = $Entries[0].Timestamp
    Assert-Condition (($firstTimestamp.Second % 2) -eq 0) 'Source package ZIP timestamp is not normalized to an even second.'
    foreach ($entry in $Entries) {
        $path = [string]$entry.Path
        Assert-Condition (-not [string]::IsNullOrWhiteSpace($path)) 'Source package contains an empty entry name.'
        Assert-Condition (-not $path.Contains('\', [StringComparison]::Ordinal)) "Backslashes are forbidden in source package entry names: $path"
        Assert-Condition (-not $path.StartsWith('/', [StringComparison]::Ordinal)) "Rooted source package entry is forbidden: $path"
        Assert-Condition ($path -notmatch '^[A-Za-z]:') "Drive-rooted source package entry is forbidden: $path"
        Assert-Condition ($entry.Timestamp -eq $firstTimestamp) "Source package entry timestamps are inconsistent: $path"
        Assert-Condition ($exact.Add($path)) "Duplicate source package entry is forbidden: $path"
        Assert-Condition ($caseFolded.Add($path)) "Case-colliding source package entry is forbidden: $path"

        $segments = @($path.Split('/'))
        Assert-Condition ($segments.Count -gt 1) "Source package entry lacks the required package root: $path"
        Assert-Condition ($segments[0] -ceq $packageRootName) "Unexpected source package root: $path"
        foreach ($segment in $segments) {
            Assert-Condition (-not [string]::IsNullOrEmpty($segment)) "Empty source package path segment is forbidden: $path"
            Assert-Condition ($segment -cne '.' -and $segment -cne '..') "Traversal source package entry is forbidden: $path"
            Assert-Condition (-not $segment.Contains(':', [StringComparison]::Ordinal)) "Alternate-data-stream syntax is forbidden: $path"
        }
    }
}

function Test-DocxEntry {
    param([Parameter(Mandatory)][byte[]]$Bytes)

    $memory = [IO.MemoryStream]::new($Bytes, $false)
    try {
        $archive = [IO.Compression.ZipArchive]::new($memory, [IO.Compression.ZipArchiveMode]::Read, $false)
        try {
            Assert-Condition ($archive.Entries.Count -eq $expectedManualEntries) "The Connector user manual must contain exactly $expectedManualEntries OOXML entries; found $($archive.Entries.Count)."
            $names = @($archive.Entries | ForEach-Object FullName)
            Assert-Condition ($names -ccontains '[Content_Types].xml') 'The Connector user manual is not a valid OOXML package.'
            Assert-Condition ($names -ccontains 'word/document.xml') 'The Connector user manual is missing word/document.xml.'
            foreach ($name in $names) {
                Assert-Condition (-not $name.Contains('\', [StringComparison]::Ordinal)) 'The Connector user manual contains a non-normalized OOXML path.'
                Assert-Condition ($name -notmatch '(?i)(^|/)(activeX|embeddings)(/|$)') 'The Connector user manual contains forbidden active or embedded content.'
                Assert-Condition ($name -notmatch '(?i)(vbaProject\.bin|\.(exe|dll|com|scr|js|jse|vbs|vbe|ps1|bat|cmd)$)') 'The Connector user manual contains forbidden executable, macro, or script content.'
            }
        }
        finally {
            $archive.Dispose()
        }
    }
    catch {
        if ($_.Exception.Message -like 'The Connector user manual*') {
            throw
        }
        throw 'The Connector user manual is not a readable OOXML document.'
    }
    finally {
        $memory.Dispose()
    }
}

# A third-party source archive may hold source only: no nested archive, no
# path that leaves the archive, and no Windows executable by name or by
# content, except the members the release record pins by exact path and
# SHA-256 (nestedExecutables). Every pinned member must be present.
function Test-NestedSourceArchive {
    param([Parameter(Mandatory)][byte[]]$Bytes, [Parameter(Mandatory)][string]$Label)

    $allowed = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    $pinned = $thirdPartyByEntry[$Label].PSObject.Properties['nestedExecutables']
    if ($null -ne $pinned) {
        foreach ($member in @($pinned.Value)) { $allowed[[string]$member.path] = [string]$member.sha256 }
    }
    $seenPinned = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

    $memory = [IO.MemoryStream]::new($Bytes, $false)
    try {
        $archive = [IO.Compression.ZipArchive]::new($memory, [IO.Compression.ZipArchiveMode]::Read, $false)
        try {
            Assert-Condition ($archive.Entries.Count -gt 0 -and $archive.Entries.Count -le 20000) "Third-party source archive has an unexpected entry count: $Label"
            foreach ($entry in $archive.Entries) {
                $name = [string]$entry.FullName
                Assert-Condition (-not $name.StartsWith('/') -and $name -notmatch '^[A-Za-z]:' -and @($name.Replace('\', '/').Split('/')) -notcontains '..') "Third-party source archive entry leaves the archive: $Label"
                if ($name.EndsWith('/') -or $name.EndsWith('\')) { continue }
                Assert-Condition ($name -notmatch '(?i)\.(zip|7z|rar|tar|gz|tgz|bz2|xz|jar|cab)$') "Third-party source archive contains a nested archive: $Label"
                $stream = $entry.Open()
                $buffer = [IO.MemoryStream]::new()
                try {
                    $stream.CopyTo($buffer)
                    $content = $buffer.ToArray()
                }
                finally {
                    $buffer.Dispose()
                    $stream.Dispose()
                }
                $isExecutable = $name -match '(?i)\.(exe|dll|sys|ocx|cpl|scr|com|msi|msp|drv|efi|pdb)$' -or
                    ($content.Length -ge 2 -and $content[0] -eq 0x4D -and $content[1] -eq 0x5A)
                if ($isExecutable) {
                    Assert-Condition ($allowed.ContainsKey($name) -and (Get-Sha256Bytes -Bytes $content) -ceq $allowed[$name]) "Third-party source archive contains an executable the release record does not pin: $Label"
                    [void]$seenPinned.Add($name)
                }
            }
            Assert-Condition ($seenPinned.Count -eq $allowed.Count) "Third-party source archive is missing a pinned executable: $Label"
        }
        finally {
            $archive.Dispose()
        }
    }
    catch {
        if ($_.Exception.Message -like 'Third-party source archive*') {
            throw
        }
        throw "Third-party source archive is not a readable ZIP: $Label"
    }
    finally {
        $memory.Dispose()
    }
}

function Test-ForbiddenEntry {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][AllowEmptyCollection()][byte[]]$Bytes
    )

    Assert-Condition ($Path -notmatch '(?i)(^|/)(\.git|Testing_env|bin|obj|TestResults|\.vs|\.delete|memory|cert|logs?|browser[-_ ]?profiles?|credentials?|cookies?|temp|tmp)(/|$)') "Forbidden source-package path rule matched: $Path"

    # The reviewed exceptions: exact entry, exact bytes.
    if ($pinnedBinaryHashes.ContainsKey($Path)) {
        Assert-Condition ((Get-Sha256Bytes -Bytes $Bytes) -ceq $pinnedBinaryHashes[$Path]) "Pinned binary does not match its reviewed SHA-256: $Path"
        return
    }
    if ($thirdPartyByEntry.ContainsKey($Path)) {
        $source = $thirdPartyByEntry[$Path]
        Assert-Condition ($Bytes.LongLength -eq [long]$source.bytes -and (Get-Sha256Bytes -Bytes $Bytes) -ceq [string]$source.sha256) "Third-party source archive does not match its reviewed size and SHA-256: $Path"
        Test-NestedSourceArchive -Bytes $Bytes -Label $Path
        return
    }

    Assert-Condition ($Path -notmatch '(?i)\.(exe|dll|pdb|nupkg|pfx|p12|pem|key|cer)$') "Forbidden source-package extension rule matched: $Path"
    if ($Bytes.Length -ge 2) {
        Assert-Condition (-not ($Bytes[0] -eq 0x4D -and $Bytes[1] -eq 0x5A)) "Forbidden PE executable content rule matched: $Path"
    }

    if ($Path.EndsWith('.docx', [StringComparison]::OrdinalIgnoreCase)) {
        Assert-Condition ($Path -ceq $manualPath) "Only the reviewed Connector user manual DOCX is permitted: $Path"
        Test-DocxEntry -Bytes $Bytes
        return
    }
    Assert-Condition ($Path -notmatch '(?i)\.(zip|7z|rar|tar|gz|tgz|bz2|xz|jar|docm|xlsm|pptm)$') "Nested archive or active document is forbidden: $Path"

    $text = [Text.Encoding]::UTF8.GetString($Bytes)
    Assert-Condition ($text -notmatch '-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----') "Private-key content rule matched: $Path"
    Assert-Condition ($text -notmatch '(?<![A-Z0-9])AKIA[A-Z0-9]{16}(?![A-Z0-9])') "AWS access-key content rule matched: $Path"
    Assert-Condition ($text -notmatch '(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])') "JWT content rule matched: $Path"

    $isTestPath = $Path -match '(?i)(^|/)[^/]*tests?[^/]*/'
    if (-not $isTestPath) {
        Assert-Condition ($text -notmatch '(?im)\b(password|secret|token)\b\s*[:=]\s*["''][^"''\r\n]{8,}["'']') "Literal credential-assignment content rule matched: $Path"
    }
}

function Get-TreeDigest {
    param([Parameter(Mandatory)][object[]]$Records)

    $paths = @(Get-OrdinalSortedStrings -Values ([string[]]@($Records | ForEach-Object path)))
    $byPath = @{}
    foreach ($record in $Records) {
        $byPath[[string]$record.path] = $record
    }
    $lines = @($paths | ForEach-Object {
        $record = $byPath[$_]
        "$($record.path)|$($record.length)|$($record.sha256)"
    })
    Get-Sha256Bytes -Bytes ([Text.Encoding]::UTF8.GetBytes(($lines -join "`n")))
}

function Test-Manifest {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][object[]]$Entries
    )

    Assert-Condition ([int]$Manifest.schemaVersion -eq 1) 'Source-package manifest schemaVersion must be 1.'
    Assert-Condition ($Manifest.packageFormat -ceq 'theconnector-internal-source') 'Source-package manifest format is incorrect.'
    Assert-Condition ([int]$Manifest.formatVersion -eq 2) 'Source-package manifest formatVersion must be 2.'
    Assert-Condition ($Manifest.applicationVersion -ceq $applicationVersion) "Source-package application version must be $applicationVersion."
    Assert-Condition ($Manifest.packageRoot -ceq $packageRootName) 'Source-package manifest root is incorrect.'
    $manifestTimestamp = [DateTimeOffset]$Manifest.timestamp
    Assert-Condition ($Entries[0].Timestamp.DateTime.Ticks -eq $manifestTimestamp.UtcDateTime.Ticks) 'Source-package ZIP timestamp does not match the manifest timestamp.'

    Assert-Condition ($Manifest.sources.connector.remote -ceq $connectorRemote) 'Connector source remote is incorrect.'
    Assert-Condition ($Manifest.sources.connector.commit -match '^[0-9a-f]{40}$') 'Connector source commit is invalid.'
    Assert-Condition (-not [string]::IsNullOrWhiteSpace([string]$Manifest.sources.connector.refLabel)) 'Connector source ref label is missing.'
    Assert-Condition ($Manifest.sources.connector.treeSha256 -match '^[A-F0-9]{64}$') 'Connector source tree digest is invalid.'
    Assert-Condition ($Manifest.sources.fzConnector.remote -ceq $fzConnectorRemote) 'FZConnector source remote is incorrect.'
    Assert-Condition ($Manifest.sources.fzConnector.refLabel -ceq $fzConnectorTag) "FZConnector source ref must be $fzConnectorTag."
    Assert-Condition ($Manifest.sources.fzConnector.commit -ceq $fzConnectorCommit) 'FZConnector source commit is incorrect.'
    Assert-Condition ([int]$Manifest.sources.fzConnector.trackedFiles -eq $expectedFzTrackedFiles) 'FZConnector tracked-file count is incorrect.'
    Assert-Condition ([int]$Manifest.sources.fzConnector.excludedFiles -eq $expectedFzExcludedFiles) 'FZConnector exclusion count is incorrect.'
    Assert-Condition ([int]$Manifest.sources.fzConnector.packagedFiles -eq $expectedFzPackagedFiles) 'FZConnector packaged-file count is incorrect.'
    Assert-ExactStringSet -Actual ([string[]]@($Manifest.sources.fzConnector.excludedRoots)) -Expected $expectedFzExcludedRoots -Label 'FZConnector excluded roots'

    # The manifest's exceptions must be exactly the reviewed ones.
    Assert-ExactStringSet `
        -Actual ([string[]]@($Manifest.exceptions.pinnedBinaries | ForEach-Object { "$($_.path)|$($_.sha256)" })) `
        -Expected ([string[]]@($identity.sourcePackage.pinnedBinaries | ForEach-Object { "source/TheConnector/$($_.path)|$($_.sha256)" })) `
        -Label 'Source-package pinned binaries'
    Assert-ExactStringSet `
        -Actual ([string[]]@($Manifest.exceptions.thirdPartySources | ForEach-Object { "$($_.id)|$($_.packagePath)|$($_.bytes)|$($_.sha256)" })) `
        -Expected ([string[]]@($thirdPartySources | ForEach-Object { "$($_.id)|$($_.packagePath)|$($_.bytes)|$($_.sha256)" })) `
        -Label 'Source-package third-party sources'

    $requiredFiles = @(
        'SOURCE-PACKAGE-README.md',
        'SOURCE-USE-NOTICE.md',
        'bom.cdx.json',
        'source/TheConnector/The Connector.sln',
        'source/TheConnector/DEVELOPING.md',
        'source/FZConnector/COPYING',
        'source/FZConnector/BUILD_DEPS.md',
        'source/FZConnector/INSTALL',
        'source/FZConnector/RELEASE.md',
        'source/FZConnector/src/engine/connector/pipe_message_limits.h'
    ) + @($thirdPartySources | ForEach-Object { [string]$_.packagePath })
    Assert-ExactStringSet -Actual ([string[]]@($Manifest.requiredFiles)) -Expected ([string[]]$requiredFiles) -Label 'Source-package required files'

    $payload = @($Manifest.payload)
    $payloadPaths = [string[]]@($payload | ForEach-Object { [string]$_.path })
    $sortedPayload = @(Get-OrdinalSortedStrings -Values $payloadPaths)
    Assert-Condition (($payloadPaths -join "`n") -ceq ($sortedPayload -join "`n")) 'Source-package manifest payload is not ordinally sorted.'
    Assert-Condition (@($payloadPaths | Select-Object -Unique).Count -eq $payloadPaths.Count) 'Source-package manifest payload contains duplicate paths.'

    $entryByPath = @{}
    foreach ($entry in $Entries) {
        $entryByPath[[string]$entry.Path] = $entry
    }
    $expectedEntries = [Collections.Generic.List[string]]::new()
    $expectedEntries.Add("${packageRootPrefix}MANIFEST.json")
    foreach ($record in $payload) {
        $relative = [string]$record.path
        Assert-Condition (-not [string]::IsNullOrWhiteSpace($relative)) 'Source-package manifest contains an empty payload path.'
        Assert-Condition (-not $relative.StartsWith('/', [StringComparison]::Ordinal) -and -not $relative.Contains('\', [StringComparison]::Ordinal)) "Source-package manifest contains a non-normalized payload path: $relative"
        Assert-Condition (@($relative.Split('/')) -notcontains '..') "Source-package manifest contains traversal: $relative"
        Assert-Condition ([long]$record.length -ge 0) "Source-package manifest contains a negative length: $relative"
        Assert-Condition ($record.sha256 -match '^[A-F0-9]{64}$') "Source-package manifest contains an invalid SHA-256: $relative"
        $fullPath = "$packageRootPrefix$relative"
        Assert-Condition ($entryByPath.ContainsKey($fullPath)) "Source-package manifest references a missing entry: $relative"
        $entry = $entryByPath[$fullPath]
        Assert-Condition ([long]$record.length -eq [long]$entry.Length) "Source-package manifest length mismatch: $relative"
        Assert-Condition ($record.sha256 -ceq $entry.Sha256) "Source-package manifest SHA-256 mismatch: $relative"
        $expectedEntries.Add($fullPath)
    }
    Assert-ExactStringSet -Actual ([string[]]@($Entries | ForEach-Object Path)) -Expected $expectedEntries.ToArray() -Label 'Source-package ZIP/manifest membership'
    foreach ($required in $requiredFiles) {
        Assert-Condition ($payloadPaths -ccontains $required) "Source-package required payload entry is missing: $required"
    }
    # A kept binary must be present, not just allowed.
    foreach ($pinnedEntry in $pinnedBinaryHashes.Keys) {
        Assert-Condition ($entryByPath.ContainsKey($pinnedEntry)) "Source-package pinned binary is missing: $pinnedEntry"
    }

    $connectorPrefix = 'source/TheConnector/'
    $fzPrefix = 'source/FZConnector/'
    $connectorRecords = @($payload | Where-Object { $_.path.StartsWith($connectorPrefix, [StringComparison]::Ordinal) } | ForEach-Object {
        [pscustomobject]@{ path = [string]$_.path; length = [long]$_.length; sha256 = [string]$_.sha256 }
    })
    $fzRecords = @($payload | Where-Object { $_.path.StartsWith($fzPrefix, [StringComparison]::Ordinal) } | ForEach-Object {
        [pscustomobject]@{ path = [string]$_.path; length = [long]$_.length; sha256 = [string]$_.sha256 }
    })
    Assert-Condition ($connectorRecords.Count -eq [int]$Manifest.sources.connector.files) 'Connector source-file count does not match the manifest payload.'
    Assert-Condition ($fzRecords.Count -eq $expectedFzPackagedFiles) 'FZConnector source-file count does not match the manifest payload.'
    $connectorTreeDigest = Get-TreeDigest -Records $connectorRecords
    $fzTreeDigest = Get-TreeDigest -Records $fzRecords
    Assert-Condition ($connectorTreeDigest -ceq $Manifest.sources.connector.treeSha256) "Connector source-tree digest does not match the manifest payload: $connectorTreeDigest / $($Manifest.sources.connector.treeSha256)"
    Assert-Condition ($fzTreeDigest -ceq $Manifest.sources.fzConnector.treeSha256) "FZConnector source-tree digest does not match the manifest payload: $fzTreeDigest / $($Manifest.sources.fzConnector.treeSha256)"
}

function Get-ComponentProperty {
    param([Parameter(Mandatory)][object]$Component, [Parameter(Mandatory)][string]$Name)
    $matches = @($Component.properties | Where-Object { $_.name -ceq $Name })
    Assert-Condition ($matches.Count -eq 1) "SBOM component property must occur exactly once: $Name"
    [string]$matches[0].value
}

function Test-SourceSbom {
    param(
        [Parameter(Mandatory)][object]$Sbom,
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][object[]]$Entries
    )

    $packageRef = "source-package:theconnector:$applicationVersion"
    Assert-Condition ($Sbom.'$schema' -ceq 'https://cyclonedx.org/schema/bom-1.6.schema.json') 'Source SBOM schema URI is incorrect.'
    Assert-Condition ($Sbom.bomFormat -ceq 'CycloneDX' -and $Sbom.specVersion -ceq '1.6' -and [int]$Sbom.version -eq 1) 'Source SBOM must be CycloneDX 1.6 version 1.'
    Assert-Condition ($Sbom.metadata.component.'bom-ref' -ceq $packageRef) 'Source SBOM package component is incorrect.'
    Assert-Condition ($Sbom.metadata.component.version -ceq $applicationVersion) 'Source SBOM package version is incorrect.'
    Assert-Condition (([DateTimeOffset]$Sbom.metadata.timestamp).UtcDateTime -eq ([DateTimeOffset]$Manifest.timestamp).UtcDateTime) 'Source SBOM timestamp does not match the manifest.'

    $entryByPath = @{}
    foreach ($entry in $Entries) { $entryByPath[[string]$entry.Path] = $entry }
    $licenseManifestPath = "${packageRootPrefix}source/TheConnector/TheConnectorApp/Licenses/manifest.json"
    Assert-Condition ($entryByPath.ContainsKey($licenseManifestPath)) 'Source package is missing the license manifest.'
    $licenseManifest = ConvertFrom-JsonBytes -Bytes $entryByPath[$licenseManifestPath].Bytes -Label 'License manifest'
    $licenseRecords = @($licenseManifest.files)
    Assert-Condition ($licenseRecords.Count -gt 0) 'Source license manifest contains no records.'
    $licenseGroupCount = Get-LicenseComponentGroupCount -Records $licenseRecords

    $components = @($Sbom.components)
    $expectedComponents = 2 + $thirdPartySources.Count + $licenseGroupCount
    Assert-Condition ($components.Count -eq $expectedComponents) "Source SBOM must contain exactly $expectedComponents components; found $($components.Count)."
    $refs = [string[]]@($components | ForEach-Object { [string]$_.'bom-ref' })
    Assert-Condition (@($refs | Select-Object -Unique).Count -eq $refs.Count) 'Source SBOM contains duplicate component references.'
    $connector = @($components | Where-Object { $_.'bom-ref' -ceq 'source:theconnector' })
    $fz = @($components | Where-Object { $_.'bom-ref' -ceq 'source:fzconnector' })
    Assert-Condition ($connector.Count -eq 1 -and $fz.Count -eq 1) 'Source SBOM must contain the two exact source components.'
    Assert-Condition ((Get-ComponentProperty -Component $connector[0] -Name 'theconnector:source-remote') -ceq $connectorRemote) 'Connector SBOM remote is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $connector[0] -Name 'theconnector:source-ref') -ceq $Manifest.sources.connector.refLabel) 'Connector SBOM ref is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $connector[0] -Name 'theconnector:source-commit') -ceq $Manifest.sources.connector.commit) 'Connector SBOM commit is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $connector[0] -Name 'theconnector:source-file-count') -ceq [string]$Manifest.sources.connector.files) 'Connector SBOM file count is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $connector[0] -Name 'theconnector:source-tree-sha256') -ceq $Manifest.sources.connector.treeSha256) 'Connector SBOM tree digest is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-remote') -ceq $fzConnectorRemote) 'FZConnector SBOM remote is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-ref') -ceq $fzConnectorTag) 'FZConnector SBOM ref is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-commit') -ceq $fzConnectorCommit) 'FZConnector SBOM commit is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-tracked-file-count') -ceq [string]$expectedFzTrackedFiles) 'FZConnector SBOM tracked-file count is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-excluded-file-count') -ceq [string]$expectedFzExcludedFiles) 'FZConnector SBOM exclusion count is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-file-count') -ceq [string]$expectedFzPackagedFiles) 'FZConnector SBOM source-file count is incorrect.'
    Assert-Condition ((Get-ComponentProperty -Component $fz[0] -Name 'theconnector:source-tree-sha256') -ceq $Manifest.sources.fzConnector.treeSha256) 'FZConnector SBOM tree digest is incorrect.'

    $thirdPartyRefs = [Collections.Generic.List[string]]::new()
    foreach ($source in $thirdPartySources) {
        $reference = "source:third-party:$($source.id)"
        $match = @($components | Where-Object { $_.'bom-ref' -ceq $reference })
        Assert-Condition ($match.Count -eq 1) "Source SBOM is missing the third-party source component: $reference"
        $component = $match[0]
        Assert-Condition ($component.name -ceq $source.name -and $component.version -ceq $source.version) "Source SBOM third-party name or version is incorrect: $reference"
        Assert-Condition (@($component.hashes).Count -eq 1 -and $component.hashes[0].alg -ceq 'SHA-256' -and $component.hashes[0].content -ceq $source.sha256) "Source SBOM third-party hash is incorrect: $reference"
        Assert-Condition (@($component.licenses).Count -eq 1 -and $component.licenses[0].license.name -ceq $source.license) "Source SBOM third-party license is incorrect: $reference"
        Assert-Condition ((Get-ComponentProperty -Component $component -Name 'theconnector:component-kind') -ceq 'third-party-source') "Source SBOM third-party kind is incorrect: $reference"
        Assert-Condition ((Get-ComponentProperty -Component $component -Name 'theconnector:package-path') -ceq $source.packagePath) "Source SBOM third-party package path is incorrect: $reference"
        $thirdPartyRefs.Add($reference)
    }

    $licenseComponents = @($components | Where-Object {
        @($_.properties | Where-Object { $_.name -ceq 'theconnector:component-kind' -and $_.value -ceq 'license-manifest' }).Count -eq 1
    })
    Assert-Condition ($licenseComponents.Count -eq $licenseGroupCount) "Source SBOM must contain exactly $licenseGroupCount license-manifest components."
    $allLicenseRefs = [Collections.Generic.List[string]]::new()
    $fzLicenseRefs = [Collections.Generic.List[string]]::new()
    $seenGroups = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($component in $licenseComponents) {
        $name = [string]$component.name
        $version = [string]$component.version
        $groupKey = "$name`0$version"
        Assert-Condition ($seenGroups.Add($groupKey)) "Source SBOM contains a duplicate license component: $name $version"
        $records = @($licenseRecords | Where-Object { $_.component -ceq $name -and $_.version -ceq $version })
        Assert-Condition ($records.Count -gt 0) "Source SBOM license component has no manifest records: $name $version"
        $recordPaths = @(Get-OrdinalSortedStrings -Values ([string[]]@($records | ForEach-Object path)))
        $recordByPath = @{}
        foreach ($record in $records) { $recordByPath[[string]$record.path] = $record }
        $expectedRef = 'source-package:license:{0}' -f (Get-StableHash -Value $groupKey).Substring(0, 24).ToLowerInvariant()
        Assert-Condition ($component.'bom-ref' -ceq $expectedRef) "Source SBOM license component reference is incorrect: $name $version"
        Assert-Condition (@($component.properties).Count -eq (1 + (4 * $records.Count))) "Source SBOM license properties are incomplete: $name $version"
        for ($index = 0; $index -lt $recordPaths.Count; $index++) {
            $record = $recordByPath[$recordPaths[$index]]
            $prefix = 'theconnector:license-record:{0:D2}' -f ($index + 1)
            Assert-Condition ((Get-ComponentProperty -Component $component -Name "$prefix`:path") -ceq $record.path) "Source SBOM license path is incorrect: $name $version"
            Assert-Condition ((Get-ComponentProperty -Component $component -Name "$prefix`:sha256") -ceq $record.sha256) "Source SBOM license hash is incorrect: $name $version"
            Assert-Condition ((Get-ComponentProperty -Component $component -Name "$prefix`:license") -ceq $record.license) "Source SBOM license identity is incorrect: $name $version"
            Assert-Condition ((Get-ComponentProperty -Component $component -Name "$prefix`:source") -ceq $record.source) "Source SBOM license source is incorrect: $name $version"
        }
        $actualLicenses = [string[]]@($component.licenses | ForEach-Object { [string]$_.license.name })
        $expectedLicenses = [string[]]@($records | ForEach-Object license | Select-Object -Unique)
        Assert-ExactStringSet -Actual $actualLicenses -Expected $expectedLicenses -Label "Source SBOM licenses for $name $version"
        $allLicenseRefs.Add($expectedRef)
        if (@($records | Where-Object { $_.path -like 'fzconnector/*' }).Count -gt 0) {
            $fzLicenseRefs.Add($expectedRef)
        }
    }
    Assert-Condition ($seenGroups.Count -eq $licenseGroupCount) "Source SBOM license groups do not cover the $licenseGroupCount license components."

    $dependencies = @($Sbom.dependencies)
    $dependencyByRef = @{}
    foreach ($dependency in $dependencies) {
        Assert-Condition (-not $dependencyByRef.ContainsKey([string]$dependency.ref)) "Source SBOM contains a duplicate dependency ref: $($dependency.ref)"
        $dependencyByRef[[string]$dependency.ref] = $dependency
    }
    Assert-Condition ($dependencies.Count -eq (3 + $thirdPartySources.Count + $licenseGroupCount)) 'Source SBOM dependency count is incorrect.'
    Assert-ExactStringSet -Actual ([string[]]@($dependencyByRef[$packageRef].dependsOn)) -Expected ([string[]](@('source:theconnector', 'source:fzconnector') + $thirdPartyRefs.ToArray())) -Label 'Source-package dependency edge'
    Assert-ExactStringSet -Actual ([string[]]@($dependencyByRef['source:theconnector'].dependsOn)) -Expected $allLicenseRefs.ToArray() -Label 'Connector license dependency edges'
    Assert-ExactStringSet -Actual ([string[]]@($dependencyByRef['source:fzconnector'].dependsOn)) -Expected $fzLicenseRefs.ToArray() -Label 'FZConnector license dependency edges'
    foreach ($reference in @($thirdPartyRefs) + @($allLicenseRefs)) {
        Assert-Condition ($dependencyByRef.ContainsKey($reference)) "Source SBOM is missing a dependency node: $reference"
        Assert-Condition (@($dependencyByRef[$reference].dependsOn).Count -eq 0) "Source SBOM dependency node must be terminal: $reference"
    }

    $identityLines = @(
        $Manifest.sources.connector.commit,
        $Manifest.sources.connector.refLabel,
        $Manifest.sources.connector.treeSha256,
        $Manifest.sources.fzConnector.commit,
        $Manifest.sources.fzConnector.treeSha256,
        ($allLicenseRefs -join ',')
    ) + @($thirdPartySources | ForEach-Object { "$($_.id)|$($_.sha256)" })
    Assert-Condition ($Sbom.serialNumber -ceq (Get-DeterministicSerial -Identity ($identityLines -join "`n"))) 'Source SBOM deterministic serial number is incorrect.'
}

function Invoke-CheckedProcess {
    param(
        [Parameter(Mandatory)][string]$File,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][string]$Label,
        [ValidateRange(1, 2097152)][int]$MaximumOutputLength = 8000
    )

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $File
    $start.WorkingDirectory = $WorkingDirectory
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        Assert-Condition ($process.Start()) "$Label could not be started."
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $output = (($stdout.GetAwaiter().GetResult(), $stderr.GetAwaiter().GetResult()) -join "`n").Trim()
        if ($process.ExitCode -ne 0) {
            if ($output.Length -gt 8000) { $output = $output.Substring($output.Length - 8000) }
            throw "$Label failed with exit code $($process.ExitCode).`n$output"
        }
        if ($output.Length -gt $MaximumOutputLength) { $output = $output.Substring($output.Length - $MaximumOutputLength) }
        $output
    }
    finally {
        $process.Dispose()
    }
}

function Export-ExpectedGitTree {
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string]$Commit,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][bool]$FilterFzResidue
    )

    New-Item -ItemType Directory -Path $Destination | Out-Null
    $archivePath = "$Destination.zip"
    Invoke-CheckedProcess -File 'git' -Arguments @('-C', $Repository, 'archive', '--format=zip', '--output', $archivePath, $Commit) -WorkingDirectory $Repository -Label 'Git source export' | Out-Null
    try {
        Expand-Archive -LiteralPath $archivePath -DestinationPath $Destination
    }
    finally {
        if (Test-Path -LiteralPath $archivePath) { Remove-Item -LiteralPath $archivePath -Force }
    }

    if ($FilterFzResidue) {
        $trackedText = Invoke-CheckedProcess -File 'git' -Arguments @('-C', $Repository, 'ls-tree', '-r', '--name-only', $Commit) -WorkingDirectory $Repository -Label 'FZConnector source inventory' -MaximumOutputLength 2097152
        $tracked = @($trackedText -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        Assert-Condition ($tracked.Count -eq $expectedFzTrackedFiles) 'FZConnector Git source inventory count is incorrect.'
        $excluded = @($tracked | Where-Object { $_ -match '(^|/)(bin|obj)/' })
        Assert-Condition ($excluded.Count -eq $expectedFzExcludedFiles) 'FZConnector Git residue exclusion count is incorrect.'
        $excludedRoots = [string[]]@($excluded | ForEach-Object { ($_ -split '/')[0..1] -join '/' } | Select-Object -Unique)
        Assert-ExactStringSet -Actual $excludedRoots -Expected $expectedFzExcludedRoots -Label 'FZConnector Git residue exclusion roots'
        foreach ($relative in $excluded) {
            $candidate = Join-Path $Destination $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
            Assert-Condition (Test-Path -LiteralPath $candidate -PathType Leaf) "FZConnector excluded Git file is absent from export: $relative"
            Remove-Item -LiteralPath $candidate -Force
        }
    }
}

function Compare-DirectoryBytes {
    param(
        [Parameter(Mandatory)][string]$Expected,
        [Parameter(Mandatory)][string]$Actual
    )

    $expectedRoot = (Resolve-Path -LiteralPath $Expected).Path
    $actualRoot = (Resolve-Path -LiteralPath $Actual).Path
    $expectedPaths = [string[]]@(Get-ChildItem -LiteralPath $expectedRoot -File -Recurse | ForEach-Object { [IO.Path]::GetRelativePath($expectedRoot, $_.FullName).Replace('\', '/') })
    $actualPaths = [string[]]@(Get-ChildItem -LiteralPath $actualRoot -File -Recurse | ForEach-Object { [IO.Path]::GetRelativePath($actualRoot, $_.FullName).Replace('\', '/') })
    Assert-ExactStringSet -Actual $actualPaths -Expected $expectedPaths -Label "Extracted source file membership for $([IO.Path]::GetFileName($Actual))"
    foreach ($relative in $expectedPaths) {
        $expectedPath = Join-Path $expectedRoot $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
        $actualPath = Join-Path $actualRoot $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
        $expectedHash = (Get-FileHash -LiteralPath $expectedPath -Algorithm SHA256).Hash
        $actualHash = (Get-FileHash -LiteralPath $actualPath -Algorithm SHA256).Hash
        Assert-Condition ($actualHash -ceq $expectedHash) "Extracted source bytes do not match Git: $relative"
    }
}

$PackagePath = (Resolve-Path -LiteralPath $PackagePath -ErrorAction Stop).Path
Assert-Condition ([IO.Path]::GetExtension($PackagePath).Equals('.zip', [StringComparison]::OrdinalIgnoreCase)) 'Source package must be a ZIP file.'
$sidecarPath = "$PackagePath.sha256"
Assert-Condition (Test-Path -LiteralPath $sidecarPath -PathType Leaf) "Source package SHA-256 sidecar is missing: $([IO.Path]::GetFileName($sidecarPath))"
$sidecarBytes = [IO.File]::ReadAllBytes($sidecarPath)
$sidecarText = [Text.UTF8Encoding]::new($false, $true).GetString($sidecarBytes)
$sidecarMatch = [regex]::Match($sidecarText, '^([A-F0-9]{64}) \*([^/\\\r\n]+)\n$', [Text.RegularExpressions.RegexOptions]::CultureInvariant)
Assert-Condition ($sidecarMatch.Success) 'Source package SHA-256 sidecar format is invalid.'
Assert-Condition ($sidecarMatch.Groups[2].Value -ceq [IO.Path]::GetFileName($PackagePath)) 'Source package SHA-256 sidecar filename is incorrect.'
$packageHash = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
Assert-Condition ($sidecarMatch.Groups[1].Value -ceq $packageHash) 'Source package SHA-256 sidecar hash does not match the ZIP.'

$entries = @(Get-ZipEntries -Path $PackagePath)
Assert-SafeEntryNames -Entries $entries
foreach ($entry in $entries) {
    Test-ForbiddenEntry -Path $entry.Path -Bytes $entry.Bytes
}

$entryByPath = @{}
foreach ($entry in $entries) { $entryByPath[[string]$entry.Path] = $entry }
$manifestPath = "${packageRootPrefix}MANIFEST.json"
$sbomPath = "${packageRootPrefix}bom.cdx.json"
Assert-Condition ($entryByPath.ContainsKey($manifestPath)) 'Source package is missing MANIFEST.json.'
Assert-Condition ($entryByPath.ContainsKey($sbomPath)) 'Source package is missing bom.cdx.json.'
$manifest = ConvertFrom-JsonBytes -Bytes $entryByPath[$manifestPath].Bytes -Label 'Source-package manifest'
Test-Manifest -Manifest $manifest -Entries $entries
$sbom = ConvertFrom-JsonBytes -Bytes $entryByPath[$sbomPath].Bytes -Label 'Source-package SBOM'
Test-SourceSbom -Sbom $sbom -Manifest $manifest -Entries $entries

if (-not [string]::IsNullOrWhiteSpace($ProjectRoot)) {
    $ProjectRoot = (Resolve-Path -LiteralPath $ProjectRoot -ErrorAction Stop).Path
    $connectorOrigin = (Invoke-CheckedProcess -File 'git' -Arguments @('-C', $ProjectRoot, 'remote', 'get-url', 'origin') -WorkingDirectory $ProjectRoot -Label 'Connector Git origin check').Trim()
    Assert-Condition ($connectorOrigin -ceq $connectorRemote) 'Connector verification repository origin is incorrect.'
    $connectorCommit = (Invoke-CheckedProcess -File 'git' -Arguments @('-C', $ProjectRoot, 'rev-parse', "$($manifest.sources.connector.commit)^{}") -WorkingDirectory $ProjectRoot -Label 'Connector Git commit check').Trim()
    Assert-Condition ($connectorCommit -ceq $manifest.sources.connector.commit) 'Connector verification repository does not contain the recorded commit.'
}
if (-not [string]::IsNullOrWhiteSpace($FzConnectorRoot)) {
    $FzConnectorRoot = (Resolve-Path -LiteralPath $FzConnectorRoot -ErrorAction Stop).Path
    $fzOrigin = (Invoke-CheckedProcess -File 'git' -Arguments @('-C', $FzConnectorRoot, 'remote', 'get-url', 'origin') -WorkingDirectory $FzConnectorRoot -Label 'FZConnector Git origin check').Trim()
    Assert-Condition ($fzOrigin -ceq $fzConnectorRemote) 'FZConnector verification repository origin is incorrect.'
    $fzTagCommit = (Invoke-CheckedProcess -File 'git' -Arguments @('-C', $FzConnectorRoot, 'rev-parse', "$fzConnectorTag^{}") -WorkingDirectory $FzConnectorRoot -Label 'FZConnector Git tag check').Trim()
    Assert-Condition ($fzTagCommit -ceq $fzConnectorCommit) "FZConnector verification repository tag $fzConnectorTag is incorrect."
}

$tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$temporaryRoot = Join-Path $tempBase ("theconnector-source-verifier-{0}" -f [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporaryRoot | Out-Null
try {
    $extractRoot = Join-Path $temporaryRoot 'extracted'
    New-Item -ItemType Directory -Path $extractRoot | Out-Null
    [IO.Compression.ZipFile]::ExtractToDirectory($PackagePath, $extractRoot)
    $extractedPackageRoot = Join-Path $extractRoot $packageRootName
    $extractedConnector = Join-Path $extractedPackageRoot 'source\TheConnector'
    $extractedFz = Join-Path $extractedPackageRoot 'source\FZConnector'

    if (-not [string]::IsNullOrWhiteSpace($ProjectRoot)) {
        $expectedConnector = Join-Path $temporaryRoot 'expected-connector'
        Export-ExpectedGitTree -Repository $ProjectRoot -Commit $manifest.sources.connector.commit -Destination $expectedConnector -FilterFzResidue $false
        Compare-DirectoryBytes -Expected $expectedConnector -Actual $extractedConnector
    }
    if (-not [string]::IsNullOrWhiteSpace($FzConnectorRoot)) {
        $expectedFz = Join-Path $temporaryRoot 'expected-fzconnector'
        Export-ExpectedGitTree -Repository $FzConnectorRoot -Commit $fzConnectorCommit -Destination $expectedFz -FilterFzResidue $true
        Compare-DirectoryBytes -Expected $expectedFz -Actual $extractedFz
    }

    $licenseVerifier = Join-Path $extractedConnector 'tools\Test-LicenseBundle.ps1'
    Assert-Condition (Test-Path -LiteralPath $licenseVerifier -PathType Leaf) 'Extracted Connector source is missing the license-bundle verifier.'
    Invoke-CheckedProcess -File 'pwsh' -Arguments @('-NoProfile', '-File', $licenseVerifier, '-ProjectRoot', $extractedConnector) -WorkingDirectory $extractedConnector -Label 'Extracted source license-bundle verification' | Out-Null

    $testSummary = $null
    if ($RunBuildTest) {
        $solution = Join-Path $extractedConnector 'The Connector.sln'
        $testProject = Join-Path $extractedConnector 'TheConnectorApp.Tests\TheConnectorApp.Tests.csproj'
        Invoke-CheckedProcess -File 'dotnet' -Arguments @('restore', $solution, '--nologo') -WorkingDirectory $extractedConnector -Label 'Extracted source restore' | Out-Null
        Invoke-CheckedProcess -File 'dotnet' -Arguments @('build', $solution, '-c', 'Release', '--no-restore', '--nologo') -WorkingDirectory $extractedConnector -Label 'Extracted source Release build' | Out-Null
        # Only the release record's exclusions are left out; every other test
        # must run and pass, with none skipped.
        $testArguments = @('test', $testProject, '-c', 'Release', '--no-restore', '--logger', 'console;verbosity=minimal')
        $testFilter = Get-ExtractedTestFilter -Identity $identity
        if ($null -ne $testFilter) { $testArguments += @('--filter', $testFilter) }
        $testOutput = Invoke-CheckedProcess -File 'dotnet' -Arguments $testArguments -WorkingDirectory $extractedConnector -Label 'Extracted source Release tests'
        $summary = [regex]::Match($testOutput, 'Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)')
        Assert-Condition ($summary.Success) 'Extracted source Release tests printed no result summary.'
        Assert-Condition ([int]$summary.Groups[1].Value -eq 0 -and [int]$summary.Groups[3].Value -eq 0) "Extracted source Release tests did not all pass: $($summary.Value)"
        $testSummary = if ($null -ne $testFilter) { "$($summary.Value) (filter $testFilter)" } else { $summary.Value }
    }
}
finally {
    $temporaryRootFull = [IO.Path]::GetFullPath($temporaryRoot)
    Assert-Condition ($temporaryRootFull.StartsWith("$tempBase$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) "Unsafe verifier temporary cleanup target: $temporaryRootFull"
    if (Test-Path -LiteralPath $temporaryRootFull) {
        Remove-Item -LiteralPath $temporaryRootFull -Recurse -Force
    }
}

[pscustomobject]@{
    PackagePath = $PackagePath
    Sha256 = $packageHash
    Entries = $entries.Count
    ConnectorCommit = [string]$manifest.sources.connector.commit
    FzConnectorCommit = $fzConnectorCommit
    PinnedBinaries = $pinnedBinaryHashes.Count
    ThirdPartySources = $thirdPartySources.Count
    StaticVerification = $true
    SourceComparison = (-not [string]::IsNullOrWhiteSpace($ProjectRoot) -and -not [string]::IsNullOrWhiteSpace($FzConnectorRoot))
    BuildTest = [bool]$RunBuildTest
    TestSummary = $testSummary
}
