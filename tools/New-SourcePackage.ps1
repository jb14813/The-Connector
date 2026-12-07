[CmdletBinding()]
param(
    [string]$OutputPath,
    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$ConnectorRef = 'HEAD',
    [string]$ConnectorRefLabel,
    [string]$FzConnectorRoot = 'C:\filezillabuild',
    # Defaults to the FZConnector tag named in the release record.
    [string]$FzConnectorRef,
    # Folder holding the third-party source archives the release record lists,
    # by file name. Defaults to artifacts\third-party under the project.
    [string]$ThirdPartySourceRoot,
    # The reviewed release record. Defaults to docs/compliance/release-identity.json
    # as committed in ConnectorRef, so a package always matches the record it carries.
    [string]$ReleaseIdentityPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseIdentity.ps1')

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Invoke-GitText {
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$Failure
    )

    $output = @(& git -C $Repository @Arguments 2>&1 | ForEach-Object { [string]$_ })
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        $detail = ($output | Select-Object -First 12) -join [Environment]::NewLine
        throw "$Failure (git exit $exitCode).`n$detail"
    }
    $output
}

function Get-GitSourceIdentity {
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string]$Ref,
        [Parameter(Mandatory)][string]$ExpectedRemote,
        [string]$ExpectedCommit
    )

    $resolvedRepository = (Resolve-Path -LiteralPath $Repository -ErrorAction Stop).Path
    $remote = ((Invoke-GitText -Repository $resolvedRepository -Arguments @('remote', 'get-url', 'origin') -Failure 'Could not read Git origin') -join "`n").Trim()
    Assert-Condition ($remote -eq $ExpectedRemote) "Unexpected Git origin for $resolvedRepository`: $remote"

    $commit = ((Invoke-GitText -Repository $resolvedRepository -Arguments @('rev-parse', "$Ref^{}") -Failure "Could not resolve Git ref $Ref") -join "`n").Trim()
    Assert-Condition ($commit -match '^[0-9a-f]{40}$') "Git ref $Ref did not resolve to a commit: $commit"
    if (-not [string]::IsNullOrWhiteSpace($ExpectedCommit)) {
        Assert-Condition ($commit -eq $ExpectedCommit) "Git ref $Ref resolved to $commit, expected $ExpectedCommit."
    }

    $timestampText = ((Invoke-GitText -Repository $resolvedRepository -Arguments @('show', '-s', '--format=%cI', $commit) -Failure "Could not read commit timestamp for $commit") -join "`n").Trim()
    $timestamp = [DateTimeOffset]::Parse($timestampText, [Globalization.CultureInfo]::InvariantCulture)

    [pscustomobject]@{
        Repository = $resolvedRepository
        Remote = $remote
        Ref = $Ref
        Commit = $commit
        Timestamp = $timestamp
    }
}

function Test-PathWithin {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Root)

    $pathFull = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    $pathFull.Equals($rootFull, [StringComparison]::OrdinalIgnoreCase) -or
        $pathFull.StartsWith("$rootFull$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)
}

function Test-OutputBoundary {
    param(
        [Parameter(Mandatory)][string]$Output,
        [Parameter(Mandatory)][string]$ProjectRoot,
        [Parameter(Mandatory)][string]$FzRoot
    )

    $outputFull = [IO.Path]::GetFullPath($Output)
    Assert-Condition ([IO.Path]::GetExtension($outputFull).Equals('.zip', [StringComparison]::OrdinalIgnoreCase)) 'Source-package output must use a .zip extension.'

    $projectFull = [IO.Path]::GetFullPath($ProjectRoot)
    $artifactsRoot = Join-Path $projectFull 'artifacts'
    if (Test-PathWithin -Path $outputFull -Root $projectFull) {
        Assert-Condition (Test-PathWithin -Path $outputFull -Root $artifactsRoot) 'Source-package output inside the Connector repository must be under artifacts.'
    }
    Assert-Condition (-not (Test-PathWithin -Path $outputFull -Root (Join-Path $projectFull 'Testing_env'))) 'Source-package output must not be written inside Testing_env.'
    Assert-Condition (-not (Test-PathWithin -Path $outputFull -Root (Join-Path $projectFull '.git'))) 'Source-package output must not be written inside Git metadata.'
    Assert-Condition (-not (Test-PathWithin -Path $outputFull -Root $FzRoot)) 'Source-package output must not be written inside the FZConnector source tree.'

    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $installedApp = Join-Path $env:LOCALAPPDATA 'TheConnector\App'
        Assert-Condition (-not (Test-PathWithin -Path $outputFull -Root $installedApp)) 'Source-package output must not be written inside the installed application.'
    }
}

function Export-GitTree {
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string]$Commit,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$TemporaryRoot
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $archive = Join-Path $TemporaryRoot ("git-export-{0}.zip" -f [guid]::NewGuid().ToString('N'))
    try {
        Invoke-GitText -Repository $Repository -Arguments @('archive', '--format=zip', '--output', $archive, $Commit) -Failure "Could not export Git commit $Commit" | Out-Null
        Expand-Archive -LiteralPath $archive -DestinationPath $Destination -Force
    }
    finally {
        if (Test-Path -LiteralPath $archive) {
            Remove-Item -LiteralPath $archive -Force
        }
    }
}

function Get-SortedRelativePaths {
    param([Parameter(Mandatory)][string]$Root)

    $rootResolved = (Resolve-Path -LiteralPath $Root -ErrorAction Stop).Path
    $paths = [Collections.Generic.List[string]]::new()
    Get-ChildItem -LiteralPath $rootResolved -File -Recurse | ForEach-Object {
        $paths.Add([IO.Path]::GetRelativePath($rootResolved, $_.FullName).Replace('\', '/'))
    }
    $result = $paths.ToArray()
    [Array]::Sort($result, [StringComparer]::Ordinal)
    $result
}

function Get-FileRecords {
    param(
        [Parameter(Mandatory)][string]$Root,
        [string]$PackagePrefix
    )

    $rootResolved = (Resolve-Path -LiteralPath $Root -ErrorAction Stop).Path
    @(
        foreach ($relative in Get-SortedRelativePaths -Root $rootResolved) {
            $path = Join-Path $rootResolved $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
            $packagePath = if ([string]::IsNullOrWhiteSpace($PackagePrefix)) {
                $relative
            }
            else {
                "$($PackagePrefix.TrimEnd('/'))/$relative"
            }
            $item = Get-Item -LiteralPath $path
            [ordered]@{
                path = $packagePath
                length = [long]$item.Length
                sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
            }
        }
    )
}

function Get-TreeDigest {
    param([Parameter(Mandatory)][object[]]$Records)

    $lines = @($Records | ForEach-Object { "$($_.path)|$($_.length)|$($_.sha256)" })
    $bytes = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
}

function Get-StableHash {
    param([Parameter(Mandatory)][string]$Value)

    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Value)))
}

function Get-DeterministicSerial {
    param([Parameter(Mandatory)][string]$Identity)

    $hex = (Get-StableHash -Value $Identity).Substring(0, 32).ToLowerInvariant().ToCharArray()
    $hex[12] = '5'
    $hex[16] = '8'
    $uuid = '{0}-{1}-{2}-{3}-{4}' -f @(
        (-join $hex[0..7]),
        (-join $hex[8..11]),
        (-join $hex[12..15]),
        (-join $hex[16..19]),
        (-join $hex[20..31])
    )
    "urn:uuid:$uuid"
}

function Write-Utf8LfText {
    param([Parameter(Mandatory)][string]$Text, [Parameter(Mandatory)][string]$Path)

    $normalized = $Text.Replace("`r`n", "`n").Replace("`r", "`n").TrimEnd("`n") + "`n"
    [IO.File]::WriteAllText($Path, $normalized, [Text.UTF8Encoding]::new($false))
}

function Write-Utf8LfJson {
    param([Parameter(Mandatory)][object]$Value, [Parameter(Mandatory)][string]$Path)

    $json = ($Value | ConvertTo-Json -Depth 100).Replace("`r`n", "`n").Replace("`r", "`n")
    Write-Utf8LfText -Text $json -Path $Path
}

function Get-LicenseComponents {
    param([Parameter(Mandatory)][object[]]$Records)

    $groups = @($Records | Group-Object -Property { "$($_.component)`0$($_.version)" } | Sort-Object Name -CaseSensitive)
    @(
        foreach ($group in $groups) {
            $records = @($group.Group | Sort-Object path -CaseSensitive)
            $name = [string]$records[0].component
            $version = [string]$records[0].version
            $bomRef = 'source-package:license:{0}' -f (Get-StableHash -Value "$name`0$version").Substring(0, 24).ToLowerInvariant()
            $properties = [Collections.Generic.List[object]]::new()
            $properties.Add([ordered]@{ name = 'theconnector:component-kind'; value = 'license-manifest' })
            for ($index = 0; $index -lt $records.Count; $index++) {
                $record = $records[$index]
                $prefix = 'theconnector:license-record:{0:D2}' -f ($index + 1)
                $properties.Add([ordered]@{ name = "$prefix`:path"; value = [string]$record.path })
                $properties.Add([ordered]@{ name = "$prefix`:sha256"; value = [string]$record.sha256 })
                $properties.Add([ordered]@{ name = "$prefix`:license"; value = [string]$record.license })
                $properties.Add([ordered]@{ name = "$prefix`:source"; value = [string]$record.source })
            }
            $licenses = @($records.license | Sort-Object -Unique -CaseSensitive | ForEach-Object {
                [ordered]@{ license = [ordered]@{ name = [string]$_ } }
            })
            [ordered]@{
                type = 'library'
                'bom-ref' = $bomRef
                name = $name
                version = $version
                licenses = $licenses
                properties = $properties.ToArray()
            }
        }
    )
}

# One SBOM component per third-party source archive the package carries.
function Get-ThirdPartyComponents {
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Sources)

    @(
        foreach ($source in $Sources) {
            [ordered]@{
                type = 'library'
                'bom-ref' = "source:third-party:$($source.id)"
                name = [string]$source.name
                version = [string]$source.version
                licenses = @([ordered]@{ license = [ordered]@{ name = [string]$source.license } })
                hashes = @([ordered]@{ alg = 'SHA-256'; content = [string]$source.sha256 })
                externalReferences = @([ordered]@{ type = 'distribution'; url = [string]$source.url })
                properties = @(
                    [ordered]@{ name = 'theconnector:component-kind'; value = 'third-party-source' },
                    [ordered]@{ name = 'theconnector:package-path'; value = [string]$source.packagePath },
                    [ordered]@{ name = 'theconnector:decision'; value = [string]$source.decision }
                )
            }
        }
    )
}

function New-SourceSbom {
    param(
        [Parameter(Mandatory)][string]$ApplicationVersion,
        [Parameter(Mandatory)][object]$Connector,
        [Parameter(Mandatory)][object]$Fz,
        [Parameter(Mandatory)][object[]]$LicenseRecords,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$ThirdPartySources,
        [Parameter(Mandatory)][DateTimeOffset]$Timestamp
    )

    $licenseComponents = @(Get-LicenseComponents -Records $LicenseRecords)
    Assert-Condition ($licenseComponents.Count -eq (Get-LicenseComponentGroupCount -Records $LicenseRecords)) 'License components do not cover every component/version identity in the manifest.'
    $thirdPartyComponents = @(Get-ThirdPartyComponents -Sources $ThirdPartySources)
    $thirdPartyRefs = @($thirdPartyComponents | ForEach-Object { $_.'bom-ref' })
    $packageRef = "source-package:theconnector:$ApplicationVersion"

    $connectorComponent = [ordered]@{
        type = 'application'
        'bom-ref' = 'source:theconnector'
        group = 'Independent Project'
        name = 'The Connector source'
        version = $ApplicationVersion
        properties = @(
            [ordered]@{ name = 'theconnector:source-remote'; value = $Connector.Remote },
            [ordered]@{ name = 'theconnector:source-ref'; value = $Connector.RefLabel },
            [ordered]@{ name = 'theconnector:source-commit'; value = $Connector.Commit },
            [ordered]@{ name = 'theconnector:source-file-count'; value = [string]$Connector.Files },
            [ordered]@{ name = 'theconnector:source-tree-sha256'; value = $Connector.TreeSha256 }
        )
    }
    $fzComponent = [ordered]@{
        type = 'application'
        'bom-ref' = 'source:fzconnector'
        group = 'Independent Project'
        name = 'FZConnector source'
        version = $Fz.Version
        licenses = @([ordered]@{ license = [ordered]@{ name = 'GNU GPL v3' } })
        properties = @(
            [ordered]@{ name = 'theconnector:source-remote'; value = $Fz.Remote },
            [ordered]@{ name = 'theconnector:source-ref'; value = $Fz.RefLabel },
            [ordered]@{ name = 'theconnector:source-commit'; value = $Fz.Commit },
            [ordered]@{ name = 'theconnector:source-tracked-file-count'; value = [string]$Fz.TrackedFiles },
            [ordered]@{ name = 'theconnector:source-excluded-file-count'; value = [string]$Fz.ExcludedFiles },
            [ordered]@{ name = 'theconnector:source-file-count'; value = [string]$Fz.Files },
            [ordered]@{ name = 'theconnector:source-tree-sha256'; value = $Fz.TreeSha256 }
        )
    }

    $allLicenseRefs = @($licenseComponents | ForEach-Object { $_.'bom-ref' })
    $fzLicenseRefs = @($licenseComponents | Where-Object {
        @($_.properties | Where-Object { $_.name -match ':path$' -and $_.value -like 'fzconnector/*' }).Count -gt 0
    } | ForEach-Object { $_.'bom-ref' })

    # Third-party archives join the serial identity by id and hash, so adding,
    # removing or replacing one changes the serial number.
    $identity = @(
        $Connector.Commit,
        $Connector.RefLabel,
        $Connector.TreeSha256,
        $Fz.Commit,
        $Fz.TreeSha256,
        ($allLicenseRefs -join ',')
    ) + @($ThirdPartySources | ForEach-Object { "$($_.id)|$($_.sha256)" })

    [ordered]@{
        '$schema' = 'https://cyclonedx.org/schema/bom-1.6.schema.json'
        bomFormat = 'CycloneDX'
        specVersion = '1.6'
        serialNumber = Get-DeterministicSerial -Identity ($identity -join "`n")
        version = 1
        metadata = [ordered]@{
            timestamp = $Timestamp.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
            supplier = [ordered]@{ name = 'Independent Project' }
            component = [ordered]@{
                type = 'application'
                'bom-ref' = $packageRef
                group = 'Independent Project'
                name = 'The Connector internal source package'
                version = $ApplicationVersion
            }
        }
        components = @($connectorComponent, $fzComponent) + $thirdPartyComponents + $licenseComponents
        dependencies = @(
            [ordered]@{ ref = $packageRef; dependsOn = @('source:theconnector', 'source:fzconnector') + $thirdPartyRefs },
            [ordered]@{ ref = 'source:theconnector'; dependsOn = $allLicenseRefs },
            [ordered]@{ ref = 'source:fzconnector'; dependsOn = $fzLicenseRefs }
        ) + @($thirdPartyRefs | ForEach-Object { [ordered]@{ ref = $_; dependsOn = @() } }) +
            @($allLicenseRefs | ForEach-Object { [ordered]@{ ref = $_; dependsOn = @() } })
    }
}

function Get-FixedZipTimestamp {
    param([Parameter(Mandatory)][DateTimeOffset]$Timestamp)

    $utc = $Timestamp.ToUniversalTime()
    $second = $utc.Second - ($utc.Second % 2)
    [DateTimeOffset]::new($utc.Year, $utc.Month, $utc.Day, $utc.Hour, $utc.Minute, $second, [TimeSpan]::Zero)
}

function Write-DeterministicZip {
    param(
        [Parameter(Mandatory)][string]$AssemblyRoot,
        [Parameter(Mandatory)][string]$Output,
        [Parameter(Mandatory)][DateTimeOffset]$Timestamp
    )

    $files = Get-SortedRelativePaths -Root $AssemblyRoot
    $stream = [IO.File]::Open($Output, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true, [Text.Encoding]::UTF8)
        try {
            foreach ($relative in $files) {
                $source = Join-Path $AssemblyRoot $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
                $entry = $zip.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = $Timestamp
                $sourceStream = [IO.File]::OpenRead($source)
                $outputStream = $entry.Open()
                try {
                    $sourceStream.CopyTo($outputStream)
                }
                finally {
                    $outputStream.Dispose()
                    $sourceStream.Dispose()
                }
            }
        }
        finally {
            $zip.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

$projectRootResolved = (Resolve-Path -LiteralPath $ProjectRoot -ErrorAction Stop).Path
$fzRootResolved = (Resolve-Path -LiteralPath $FzConnectorRoot -ErrorAction Stop).Path
if ([string]::IsNullOrWhiteSpace($ConnectorRefLabel)) {
    $ConnectorRefLabel = $ConnectorRef
}

if ($ConnectorRef -eq 'HEAD') {
    $status = @(Invoke-GitText -Repository $projectRootResolved -Arguments @('status', '--porcelain=v1') -Failure 'Could not inspect Connector worktree state')
    Assert-Condition ($status.Count -eq 0) 'Connector HEAD packaging requires a clean worktree; use an explicit committed ref while developing the package tools.'
}

$tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$temporaryRoot = Join-Path $tempBase ("theconnector-source-package-{0}" -f [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporaryRoot | Out-Null

try {
    # The release record as committed in ConnectorRef, unless one is named.
    if ([string]::IsNullOrWhiteSpace($ReleaseIdentityPath)) {
        $recordCommit = ((Invoke-GitText -Repository $projectRootResolved -Arguments @('rev-parse', "$ConnectorRef^{}") -Failure "Could not resolve Git ref $ConnectorRef") -join "`n").Trim()
        $recordText = (Invoke-GitText -Repository $projectRootResolved -Arguments @('show', "$recordCommit`:docs/compliance/release-identity.json") -Failure "Commit $recordCommit has no docs/compliance/release-identity.json") -join "`n"
        $ReleaseIdentityPath = Join-Path $temporaryRoot 'release-identity.json'
        [IO.File]::WriteAllText($ReleaseIdentityPath, $recordText, [Text.UTF8Encoding]::new($false))
    }
    $identity = Get-ReleaseIdentity -Path $ReleaseIdentityPath
    $applicationVersion = [string]$identity.release.version
    $packageRootName = "TheConnector-$applicationVersion-internal-source"
    $connectorRemote = [string]$identity.release.sourceUrl
    $fzSource = $identity.fzconnectorSource
    $pinnedBinaries = @($identity.sourcePackage.pinnedBinaries)
    $thirdPartySources = @($identity.sourcePackage.thirdPartySources)

    if ([string]::IsNullOrWhiteSpace($OutputPath)) {
        $OutputPath = Join-Path $projectRootResolved "artifacts\source\$packageRootName.zip"
    }
    elseif (-not [IO.Path]::IsPathRooted($OutputPath)) {
        $OutputPath = [IO.Path]::GetFullPath($OutputPath, $projectRootResolved)
    }
    else {
        $OutputPath = [IO.Path]::GetFullPath($OutputPath)
    }
    Test-OutputBoundary -Output $OutputPath -ProjectRoot $projectRootResolved -FzRoot $fzRootResolved

    if ([string]::IsNullOrWhiteSpace($FzConnectorRef)) {
        $FzConnectorRef = [string]$fzSource.tag
    }
    $connectorIdentity = Get-GitSourceIdentity -Repository $projectRootResolved -Ref $ConnectorRef -ExpectedRemote $connectorRemote
    Assert-Condition ($FzConnectorRef -ceq $fzSource.tag) "FZConnector source packages must use the exact reviewed tag $($fzSource.tag); received $FzConnectorRef."
    $fzIdentity = Get-GitSourceIdentity -Repository $fzRootResolved -Ref $FzConnectorRef -ExpectedRemote ([string]$fzSource.remote) -ExpectedCommit ([string]$fzSource.commit)
    $fixedTimestamp = Get-FixedZipTimestamp -Timestamp $connectorIdentity.Timestamp

    $thirdPartyRootResolved = $null
    if ($thirdPartySources.Count -gt 0) {
        if ([string]::IsNullOrWhiteSpace($ThirdPartySourceRoot)) {
            $ThirdPartySourceRoot = Join-Path $projectRootResolved 'artifacts\third-party'
        }
        $thirdPartyRootResolved = (Resolve-Path -LiteralPath $ThirdPartySourceRoot -ErrorAction Stop).Path
    }

    $assemblyRoot = Join-Path $temporaryRoot 'assembly'
    $packageRoot = Join-Path $assemblyRoot $packageRootName
    $connectorExport = Join-Path $packageRoot 'source\TheConnector'
    $fzExport = Join-Path $packageRoot 'source\FZConnector'
    New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null

    Export-GitTree -Repository $connectorIdentity.Repository -Commit $connectorIdentity.Commit -Destination $connectorExport -TemporaryRoot $temporaryRoot
    Export-GitTree -Repository $fzIdentity.Repository -Commit $fzIdentity.Commit -Destination $fzExport -TemporaryRoot $temporaryRoot

    # The binaries kept by decision must be exactly the reviewed ones.
    foreach ($binary in $pinnedBinaries) {
        $exported = Join-Path $connectorExport ([string]$binary.path).Replace('/', [IO.Path]::DirectorySeparatorChar)
        Assert-Condition (Test-Path -LiteralPath $exported -PathType Leaf) "Pinned binary is missing from the exported source: $($binary.path)"
        $exportedHash = (Get-FileHash -LiteralPath $exported -Algorithm SHA256).Hash
        Assert-Condition ($exportedHash -ceq $binary.sha256) "Pinned binary differs from its reviewed SHA-256: $($binary.path) is $exportedHash."
    }

    $fzTagPaths = @(Invoke-GitText -Repository $fzIdentity.Repository -Arguments @('ls-tree', '-r', '--name-only', $fzIdentity.Commit) -Failure 'Could not inventory FZConnector tag paths')
    Assert-Condition ($fzTagPaths.Count -eq [int]$fzSource.trackedFiles) "FZConnector tracked-file count mismatch: expected $($fzSource.trackedFiles), got $($fzTagPaths.Count)."
    $fzExcludedPaths = @($fzTagPaths | Where-Object { $_ -match '(^|/)(bin|obj)/' })
    Assert-Condition ($fzExcludedPaths.Count -eq [int]$fzSource.excludedFiles) "FZConnector generated-residue count mismatch: expected $($fzSource.excludedFiles), got $($fzExcludedPaths.Count)."
    $fzExcludedRoots = @($fzExcludedPaths | ForEach-Object { ($_ -split '/')[0..1] -join '/' } | Sort-Object -Unique -CaseSensitive)
    Assert-Condition (($fzExcludedRoots -join "`n") -ceq (@($fzSource.excludedRoots) -join "`n")) "Unexpected FZConnector generated-residue roots: $($fzExcludedRoots -join ', ')"

    foreach ($relative in $fzExcludedPaths) {
        $candidate = [IO.Path]::GetFullPath((Join-Path $fzExport $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)))
        Assert-Condition (Test-PathWithin -Path $candidate -Root $fzExport) "Unsafe FZConnector exclusion path: $relative"
        Assert-Condition (Test-Path -LiteralPath $candidate -PathType Leaf) "Expected FZConnector residue file is missing: $relative"
        Remove-Item -LiteralPath $candidate -Force
    }
    foreach ($directory in @($fzSource.excludedRoots)) {
        $candidate = Join-Path $fzExport ([string]$directory).Replace('/', [IO.Path]::DirectorySeparatorChar)
        if (Test-Path -LiteralPath $candidate) {
            Remove-Item -LiteralPath $candidate -Recurse -Force
        }
    }

    $connectorRecords = @(Get-FileRecords -Root $connectorExport -PackagePrefix 'source/TheConnector')
    $fzRecords = @(Get-FileRecords -Root $fzExport -PackagePrefix 'source/FZConnector')
    Assert-Condition ($fzRecords.Count -eq [int]$fzSource.packagedFiles) "FZConnector packaged-source count mismatch: expected $($fzSource.packagedFiles), got $($fzRecords.Count)."

    # Third-party source archives, each checked against its reviewed size and hash.
    $thirdPartyRecords = @(
        foreach ($source in $thirdPartySources) {
            $archivePath = Join-Path $thirdPartyRootResolved ([string]$source.fileName)
            Assert-Condition (Test-Path -LiteralPath $archivePath -PathType Leaf) "Third-party source archive is missing: $($source.fileName) (looked in $thirdPartyRootResolved)."
            $archiveLength = (Get-Item -LiteralPath $archivePath).Length
            $archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
            Assert-Condition ($archiveLength -eq [long]$source.bytes) "Third-party source archive $($source.fileName) is $archiveLength bytes, expected $($source.bytes)."
            Assert-Condition ($archiveHash -ceq $source.sha256) "Third-party source archive $($source.fileName) has SHA-256 $archiveHash, expected $($source.sha256)."
            $destination = Join-Path $packageRoot ([string]$source.packagePath).Replace('/', [IO.Path]::DirectorySeparatorChar)
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Copy-Item -LiteralPath $archivePath -Destination $destination
            [ordered]@{
                id = [string]$source.id
                name = [string]$source.name
                version = [string]$source.version
                license = [string]$source.license
                packagePath = [string]$source.packagePath
                bytes = [long]$source.bytes
                sha256 = [string]$source.sha256
                url = [string]$source.url
                decision = [string]$source.decision
            }
        }
    )

    $connectorTreeDigest = Get-TreeDigest -Records $connectorRecords
    $fzTreeDigest = Get-TreeDigest -Records $fzRecords
    $binaryLines = @($pinnedBinaries | ForEach-Object { "- source/TheConnector/$($_.path) (SHA-256 $($_.sha256)): $($_.reason)" })
    $thirdPartyLines = @($thirdPartyRecords | ForEach-Object { "- $($_.name) $($_.version) ($($_.license)): $($_.packagePath), $($_.bytes) bytes, SHA-256 $($_.sha256), from $($_.url) ($($_.decision))" })
    $sourceReadme = @"
# The Connector $applicationVersion Internal Source Package

This deterministic package is approved for internal Organization CST and engineering development/review. It contains no deployed runtime payload, production data, credential, entitlement, or signing key, and no executable content except the binaries listed below as kept by decision.

The Connector source:
- Repository: $connectorRemote
- Ref label: $ConnectorRefLabel
- Commit: $($connectorIdentity.Commit)
- Files: $($connectorRecords.Count)
- Tree SHA-256: $connectorTreeDigest

FZConnector corresponding source:
- Repository: $($fzSource.remote)
- Tag: $($fzSource.tag)
- Commit: $($fzSource.commit)
- Tagged entries: $($fzSource.trackedFiles)
- Excluded generated bin/obj residue: $($fzSource.excludedFiles)
- Packaged source entries: $($fzSource.packagedFiles)
- Tree SHA-256: $fzTreeDigest

Binaries kept by decision:
$(if ($binaryLines.Count) { $binaryLines -join "`n" } else { '- none' })

Third-party corresponding source:
$(if ($thirdPartyLines.Count) { $thirdPartyLines -join "`n" } else { '- none' })

Read DEVELOPING.md under source/TheConnector for build and test instructions. MANIFEST.json binds every payload file; bom.cdx.json records source and dependency/license identities. Verify the adjacent package SHA-256 sidecar before use.
"@
    Write-Utf8LfText -Text $sourceReadme -Path (Join-Path $packageRoot 'SOURCE-PACKAGE-README.md')
    Copy-Item -LiteralPath (Join-Path $connectorExport 'SOURCE-USE-NOTICE.md') -Destination (Join-Path $packageRoot 'SOURCE-USE-NOTICE.md')

    $licenseManifestPath = Join-Path $connectorExport 'TheConnectorApp\Licenses\manifest.json'
    $licenseManifest = Get-Content -LiteralPath $licenseManifestPath -Raw | ConvertFrom-Json
    $licenseRecords = @($licenseManifest.files)
    Assert-Condition ($licenseRecords.Count -gt 0) 'License manifest contains no file records.'
    Assert-Condition ($licenseManifest.releaseVersion -ceq $applicationVersion) "License manifest release $($licenseManifest.releaseVersion) does not match the release record's $applicationVersion."

    $connectorSource = [pscustomobject]@{
        Remote = $connectorIdentity.Remote
        RefLabel = $ConnectorRefLabel
        Commit = $connectorIdentity.Commit
        Files = $connectorRecords.Count
        TreeSha256 = $connectorTreeDigest
    }
    $fzSourceSummary = [pscustomobject]@{
        Remote = $fzIdentity.Remote
        RefLabel = [string]$fzSource.tag
        Version = ([string]$fzSource.tag).TrimStart('v')
        Commit = $fzIdentity.Commit
        TrackedFiles = [int]$fzSource.trackedFiles
        ExcludedFiles = [int]$fzSource.excludedFiles
        Files = $fzRecords.Count
        TreeSha256 = $fzTreeDigest
    }
    $sbom = New-SourceSbom -ApplicationVersion $applicationVersion -Connector $connectorSource -Fz $fzSourceSummary -LicenseRecords $licenseRecords -ThirdPartySources $thirdPartyRecords -Timestamp $fixedTimestamp
    Write-Utf8LfJson -Value $sbom -Path (Join-Path $packageRoot 'bom.cdx.json')

    $payload = @(Get-FileRecords -Root $packageRoot)
    $manifest = [ordered]@{
        schemaVersion = 1
        packageFormat = 'theconnector-internal-source'
        # Format 2 adds the exceptions section below.
        formatVersion = 2
        applicationVersion = $applicationVersion
        packageRoot = $packageRootName
        timestamp = $fixedTimestamp.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [Globalization.CultureInfo]::InvariantCulture)
        sources = [ordered]@{
            connector = [ordered]@{
                remote = $connectorIdentity.Remote
                refLabel = $ConnectorRefLabel
                commit = $connectorIdentity.Commit
                files = $connectorRecords.Count
                treeSha256 = $connectorTreeDigest
            }
            fzConnector = [ordered]@{
                remote = $fzIdentity.Remote
                refLabel = [string]$fzSource.tag
                commit = $fzIdentity.Commit
                trackedFiles = [int]$fzSource.trackedFiles
                excludedFiles = [int]$fzSource.excludedFiles
                excludedRoots = $fzExcludedRoots
                packagedFiles = $fzRecords.Count
                treeSha256 = $fzTreeDigest
            }
        }
        exceptions = [ordered]@{
            pinnedBinaries = @($pinnedBinaries | ForEach-Object {
                [ordered]@{ path = "source/TheConnector/$($_.path)"; sha256 = [string]$_.sha256; reason = [string]$_.reason }
            })
            thirdPartySources = $thirdPartyRecords
        }
        requiredFiles = @(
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
        ) + @($thirdPartyRecords | ForEach-Object { $_.packagePath })
        payload = $payload
    }
    Write-Utf8LfJson -Value $manifest -Path (Join-Path $packageRoot 'MANIFEST.json')

    $outputDirectory = Split-Path -Parent $OutputPath
    if (-not (Test-Path -LiteralPath $outputDirectory -PathType Container)) {
        New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    }
    $temporaryZip = Join-Path $temporaryRoot 'package.zip'
    Write-DeterministicZip -AssemblyRoot $assemblyRoot -Output $temporaryZip -Timestamp $fixedTimestamp
    $packageHash = (Get-FileHash -LiteralPath $temporaryZip -Algorithm SHA256).Hash
    $temporarySidecar = Join-Path $temporaryRoot 'package.zip.sha256'
    Write-Utf8LfText -Text "$packageHash *$([IO.Path]::GetFileName($OutputPath))" -Path $temporarySidecar

    [IO.File]::Move($temporaryZip, $OutputPath, $true)
    [IO.File]::Move($temporarySidecar, "$OutputPath.sha256", $true)

    [pscustomobject]@{
        PackagePath = $OutputPath
        Sha256 = $packageHash
        SidecarPath = "$OutputPath.sha256"
        ConnectorCommit = $connectorIdentity.Commit
        ConnectorFiles = $connectorRecords.Count
        FzConnectorCommit = $fzIdentity.Commit
        FzConnectorFiles = $fzRecords.Count
        ExcludedFzResidueFiles = $fzExcludedPaths.Count
        PinnedBinaries = $pinnedBinaries.Count
        ThirdPartySources = $thirdPartyRecords.Count
        LicenseComponents = Get-LicenseComponentGroupCount -Records $licenseRecords
        LicenseRecords = $licenseRecords.Count
    }
}
finally {
    $temporaryRootFull = [IO.Path]::GetFullPath($temporaryRoot)
    Assert-Condition ($temporaryRootFull.StartsWith("$tempBase$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) "Unsafe temporary cleanup target: $temporaryRootFull"
    if (Test-Path -LiteralPath $temporaryRootFull) {
        Remove-Item -LiteralPath $temporaryRootFull -Recurse -Force
    }
}
