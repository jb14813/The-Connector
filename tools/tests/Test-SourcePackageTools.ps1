[CmdletBinding()]
param(
    [ValidateSet('Generator', 'Verifier', 'All')]
    [string]$Mode = 'All',
    [string]$ProjectRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$FzConnectorRoot = 'C:\filezillabuild'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Invoke-ChildPowerShell {
    param(
        [Parameter(Mandatory)][string]$Script,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][bool]$ShouldSucceed,
        [Parameter(Mandatory)][string]$Label
    )

    $output = & pwsh -NoProfile -File $Script @Arguments 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
    if ($ShouldSucceed -and $exitCode -ne 0) {
        throw "$Label failed unexpectedly:`n$output"
    }
    if (-not $ShouldSucceed -and $exitCode -eq 0) {
        throw "$Label succeeded unexpectedly.`n$output"
    }
    $output
}

function Get-ZipEntryBytes {
    param(
        [Parameter(Mandatory)][string]$PackagePath,
        [Parameter(Mandatory)][string]$EntryPath
    )

    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath))
    try {
        $entry = $zip.GetEntry($EntryPath)
        if ($null -eq $entry) {
            throw "ZIP entry is missing: $EntryPath"
        }
        $stream = $entry.Open()
        try {
            $memory = [IO.MemoryStream]::new()
            $stream.CopyTo($memory)
            $memory.ToArray()
        }
        finally {
            $stream.Dispose()
            if ($null -ne $memory) {
                $memory.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Get-ZipEntryNames {
    param([Parameter(Mandatory)][string]$PackagePath)

    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath))
    try {
        @($zip.Entries | Where-Object { -not $_.FullName.EndsWith('/', [StringComparison]::Ordinal) } | ForEach-Object FullName)
    }
    finally {
        $zip.Dispose()
    }
}

function Get-ZipJson {
    param(
        [Parameter(Mandatory)][string]$PackagePath,
        [Parameter(Mandatory)][string]$EntryPath
    )

    [Text.Encoding]::UTF8.GetString((Get-ZipEntryBytes -PackagePath $PackagePath -EntryPath $EntryPath)) | ConvertFrom-Json
}

function Write-Sha256Sidecar {
    param([Parameter(Mandatory)][string]$PackagePath)

    $hash = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
    $line = "$hash *$([IO.Path]::GetFileName($PackagePath))`n"
    [IO.File]::WriteAllText("$PackagePath.sha256", $line, [Text.UTF8Encoding]::new($false))
}

function Write-MutatedZip {
    param(
        [Parameter(Mandatory)][string]$SourcePackage,
        [Parameter(Mandatory)][string]$OutputPackage,
        [ValidateSet('Replace', 'Remove', 'Add')]
        [Parameter(Mandatory)][string]$Mutation,
        [Parameter(Mandatory)][string]$EntryPath,
        [byte[]]$Bytes
    )

    $entries = [Collections.Generic.Dictionary[string, byte[]]]::new([StringComparer]::Ordinal)
    $source = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $SourcePackage))
    try {
        $timestamp = $source.Entries[0].LastWriteTime
        foreach ($entry in $source.Entries) {
            if ($entry.FullName.EndsWith('/', [StringComparison]::Ordinal)) {
                continue
            }
            $entryStream = $entry.Open()
            $memory = [IO.MemoryStream]::new()
            try {
                $entryStream.CopyTo($memory)
                $entries.Add($entry.FullName, $memory.ToArray())
            }
            finally {
                $memory.Dispose()
                $entryStream.Dispose()
            }
        }
    }
    finally {
        $source.Dispose()
    }

    switch ($Mutation) {
        'Replace' {
            Assert-Condition ($entries.ContainsKey($EntryPath)) "Mutation target is missing: $EntryPath"
            Assert-Condition ($null -ne $Bytes) 'Replace mutation requires bytes.'
            $entries[$EntryPath] = $Bytes
        }
        'Remove' {
            Assert-Condition ($entries.Remove($EntryPath)) "Mutation target is missing: $EntryPath"
        }
        'Add' {
            Assert-Condition (-not $entries.ContainsKey($EntryPath)) "Mutation target already exists: $EntryPath"
            Assert-Condition ($null -ne $Bytes) 'Add mutation requires bytes.'
            $entries.Add($EntryPath, $Bytes)
        }
    }

    $outputDirectory = Split-Path -Parent $OutputPackage
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    $paths = [string[]]$entries.Keys
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $output = [IO.Compression.ZipFile]::Open($OutputPackage, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($path in $paths) {
            $entry = $output.CreateEntry($path, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $timestamp
            $entryStream = $entry.Open()
            try {
                $entryStream.Write($entries[$path], 0, $entries[$path].Length)
            }
            finally {
                $entryStream.Dispose()
            }
        }
    }
    finally {
        $output.Dispose()
    }
    Write-Sha256Sidecar -PackagePath $OutputPackage
}

function Test-GeneratorContract {
    param(
        [Parameter(Mandatory)][string]$Generator,
        [Parameter(Mandatory)][string]$ProjectRootResolved,
        [Parameter(Mandatory)][string]$FzRootResolved,
        [Parameter(Mandatory)][string]$TempRoot
    )

    Assert-Condition (Test-Path -LiteralPath $Generator -PathType Leaf) "Source-package generator is missing: $Generator"

    $connectorCommit = (& git -C $ProjectRootResolved rev-parse HEAD 2>&1 | Out-String).Trim()
    Assert-Condition ($LASTEXITCODE -eq 0 -and $connectorCommit -match '^[0-9a-f]{40}$') 'Could not resolve the Connector HEAD commit.'

    $firstDirectory = Join-Path $TempRoot 'first'
    $secondDirectory = Join-Path $TempRoot 'second'
    New-Item -ItemType Directory -Path $firstDirectory, $secondDirectory | Out-Null
    $first = Join-Path $firstDirectory "$packageRootName.zip"
    $second = Join-Path $secondDirectory "$packageRootName.zip"

    $commonArguments = @(
        '-ProjectRoot', $ProjectRootResolved,
        '-ConnectorRef', $connectorCommit,
        '-ConnectorRefLabel', 'source-package-contract',
        '-FzConnectorRoot', $FzRootResolved,
        '-FzConnectorRef', $fzSource.tag
    )

    Invoke-ChildPowerShell -Script $Generator -Arguments (@('-OutputPath', $first) + $commonArguments) -ShouldSucceed $true -Label 'First source-package generation' | Out-Null
    Invoke-ChildPowerShell -Script $Generator -Arguments (@('-OutputPath', $second) + $commonArguments) -ShouldSucceed $true -Label 'Second source-package generation' | Out-Null

    $firstHash = (Get-FileHash -LiteralPath $first -Algorithm SHA256).Hash
    $secondHash = (Get-FileHash -LiteralPath $second -Algorithm SHA256).Hash
    Assert-Condition ($firstHash -eq $secondHash) "Unchanged source inputs produced different ZIP hashes: $firstHash / $secondHash"

    $firstSidecar = Get-Content -LiteralPath "$first.sha256" -Raw
    $secondSidecar = Get-Content -LiteralPath "$second.sha256" -Raw
    Assert-Condition ($firstSidecar -ceq $secondSidecar) 'Unchanged source inputs produced different SHA-256 sidecars.'
    Assert-Condition ($firstSidecar -ceq "$firstHash *$packageRootName.zip`n") 'SHA-256 sidecar format or content is incorrect.'

    $names = @(Get-ZipEntryNames -PackagePath $first)
    $required = @(
        "${root}SOURCE-PACKAGE-README.md",
        "${root}SOURCE-USE-NOTICE.md",
        "${root}MANIFEST.json",
        "${root}bom.cdx.json",
        "${root}source/TheConnector/The Connector.sln",
        "${root}source/TheConnector/DEVELOPING.md",
        "${root}source/FZConnector/COPYING",
        "${root}source/FZConnector/BUILD_DEPS.md",
        "${root}source/FZConnector/INSTALL",
        "${root}source/FZConnector/RELEASE.md",
        "${root}source/FZConnector/src/engine/connector/pipe_message_limits.h"
    ) + $pinnedEntries + @($thirdPartySources | ForEach-Object { "$root$($_.packagePath)" })
    foreach ($path in $required) {
        Assert-Condition ($names -ccontains $path) "Required source-package entry is missing: $path"
    }

    # Nothing forbidden, apart from the reviewed exceptions at their exact entries.
    $forbidden = @($names | Where-Object {
        ($_ -match '(?i)(^|/)(\.git|Testing_env|bin|obj|TestResults|\.vs|\.delete|memory|cert)(/|$)' -or
            $_ -match '(?i)\.(exe|dll|pdb|nupkg|pfx|p12|pem|key|cer)$') -and
        $pinnedEntries -cnotcontains $_
    })
    Assert-Condition ($forbidden.Count -eq 0) "Forbidden paths entered the source package: $($forbidden -join ', ')"

    $manifest = Get-ZipJson -PackagePath $first -EntryPath "${root}MANIFEST.json"
    Assert-Condition ($manifest.packageFormat -eq 'theconnector-internal-source') 'Unexpected source-package manifest format.'
    Assert-Condition ([int]$manifest.formatVersion -eq 2) 'Unexpected source-package manifest version.'
    Assert-Condition ($manifest.applicationVersion -eq $version) 'Unexpected source-package application version.'
    Assert-Condition ($manifest.sources.connector.commit -eq $connectorCommit) 'Manifest Connector commit mismatch.'
    Assert-Condition ($manifest.sources.connector.refLabel -eq 'source-package-contract') 'Manifest Connector ref label mismatch.'
    Assert-Condition ($manifest.sources.fzConnector.commit -eq $fzSource.commit) 'Manifest FZConnector commit mismatch.'
    Assert-Condition ([int]$manifest.sources.fzConnector.trackedFiles -eq [int]$fzSource.trackedFiles) 'Manifest FZConnector tracked-file count mismatch.'
    Assert-Condition ([int]$manifest.sources.fzConnector.excludedFiles -eq [int]$fzSource.excludedFiles) 'Manifest FZConnector excluded-file count mismatch.'
    Assert-Condition ([int]$manifest.sources.fzConnector.packagedFiles -eq [int]$fzSource.packagedFiles) 'Manifest FZConnector packaged-file count mismatch.'
    Assert-Condition (@($manifest.exceptions.pinnedBinaries).Count -eq $pinnedEntries.Count) 'Manifest pinned-binary exceptions do not match the release record.'
    Assert-Condition (@($manifest.exceptions.thirdPartySources).Count -eq $thirdPartySources.Count) 'Manifest third-party exceptions do not match the release record.'
    $payloadPaths = @($manifest.payload | ForEach-Object path)
    $sortedPayloadPaths = [string[]]$payloadPaths.Clone()
    [Array]::Sort($sortedPayloadPaths, [StringComparer]::Ordinal)
    Assert-Condition (($payloadPaths -join "`n") -ceq ($sortedPayloadPaths -join "`n")) 'Manifest payload is not ordinally sorted.'

    $sbom = Get-ZipJson -PackagePath $first -EntryPath "${root}bom.cdx.json"
    Assert-Condition ($sbom.bomFormat -eq 'CycloneDX' -and $sbom.specVersion -eq '1.6') 'Source SBOM is not CycloneDX 1.6.'
    $componentRefs = @($sbom.components | ForEach-Object { $_.'bom-ref' })
    Assert-Condition ($componentRefs -ccontains 'source:theconnector') 'Source SBOM omitted the Connector source component.'
    Assert-Condition ($componentRefs -ccontains 'source:fzconnector') 'Source SBOM omitted the FZConnector source component.'
    foreach ($source in $thirdPartySources) {
        Assert-Condition ($componentRefs -ccontains "source:third-party:$($source.id)") "Source SBOM omitted the third-party source component $($source.id)."
    }
    $licenseComponents = @($sbom.components | Where-Object {
        @($_.properties | Where-Object { $_.name -eq 'theconnector:component-kind' -and $_.value -eq 'license-manifest' }).Count -eq 1
    })
    Assert-Condition ($licenseComponents.Count -eq $expectedComponentCount) "Source SBOM license component count mismatch: $($licenseComponents.Count), expected $expectedComponentCount"
    $licensePathProperties = @($licenseComponents.properties | Where-Object { $_.name -match '^theconnector:license-record:\d+:path$' })
    Assert-Condition ($licensePathProperties.Count -eq $expectedRecordCount) "Source SBOM license record count mismatch: $($licensePathProperties.Count), expected $expectedRecordCount"

    Invoke-ChildPowerShell -Script $Generator -Arguments @(
        '-OutputPath', (Join-Path $TempRoot 'wrong-fz.zip'),
        '-ProjectRoot', $ProjectRootResolved,
        '-ConnectorRef', $connectorCommit,
        '-ConnectorRefLabel', 'source-package-contract',
        '-FzConnectorRoot', $FzRootResolved,
        '-FzConnectorRef', 'master'
    ) -ShouldSucceed $false -Label 'Wrong FZConnector ref' | Out-Null

    [pscustomobject]@{
        PackageHash = $firstHash
        Entries = $names.Count
        ConnectorCommit = $connectorCommit
        FzConnectorFiles = [int]$manifest.sources.fzConnector.packagedFiles
        PinnedBinaries = $pinnedEntries.Count
        ThirdPartySources = $thirdPartySources.Count
        LicenseComponents = $licenseComponents.Count
        LicenseRecords = $licensePathProperties.Count
    }
}

function Test-VerifierContract {
    param(
        [Parameter(Mandatory)][string]$Generator,
        [Parameter(Mandatory)][string]$Verifier,
        [Parameter(Mandatory)][string]$ProjectRootResolved,
        [Parameter(Mandatory)][string]$FzRootResolved,
        [Parameter(Mandatory)][string]$TempRoot
    )

    Assert-Condition (Test-Path -LiteralPath $Generator -PathType Leaf) "Source-package generator is missing: $Generator"
    Assert-Condition (Test-Path -LiteralPath $Verifier -PathType Leaf) "Source-package verifier is missing: $Verifier"

    $connectorCommit = (& git -C $ProjectRootResolved rev-parse HEAD 2>&1 | Out-String).Trim()
    Assert-Condition ($LASTEXITCODE -eq 0 -and $connectorCommit -match '^[0-9a-f]{40}$') 'Could not resolve the Connector HEAD commit.'
    $caseRoot = Join-Path $TempRoot 'verifier'
    New-Item -ItemType Directory -Path $caseRoot | Out-Null
    $valid = Join-Path $caseRoot "$packageRootName.zip"
    Invoke-ChildPowerShell -Script $Generator -Arguments @(
        '-OutputPath', $valid,
        '-ProjectRoot', $ProjectRootResolved,
        '-ConnectorRef', $connectorCommit,
        '-ConnectorRefLabel', 'source-package-verifier-contract',
        '-FzConnectorRoot', $FzRootResolved,
        '-FzConnectorRef', $fzSource.tag
    ) -ShouldSucceed $true -Label 'Verifier fixture generation' | Out-Null

    $verifierArguments = @('-ProjectRoot', $ProjectRootResolved, '-FzConnectorRoot', $FzRootResolved)
    Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $valid) + $verifierArguments) -ShouldSucceed $true -Label 'Valid source-package verification' | Out-Null

    $readmePath = "${root}source/TheConnector/README.md"
    $readmeBytes = [byte[]](Get-ZipEntryBytes -PackagePath $valid -EntryPath $readmePath).Clone()
    $readmeBytes[0] = $readmeBytes[0] -bxor 1
    $tampered = Join-Path $caseRoot 'tampered-readme.zip'
    Write-MutatedZip -SourcePackage $valid -OutputPackage $tampered -Mutation Replace -EntryPath $readmePath -Bytes $readmeBytes
    $tamperedOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $tampered) + $verifierArguments) -ShouldSucceed $false -Label 'Tampered source file'
    Assert-Condition ($tamperedOutput -match '(?i)(manifest|hash|sha-?256)') 'Tampered source file did not fail for manifest/hash validation.'

    $criticalPath = "${root}source/FZConnector/src/engine/connector/pipe_message_limits.h"
    $missingCritical = Join-Path $caseRoot 'missing-critical-fz-source.zip'
    Write-MutatedZip -SourcePackage $valid -OutputPackage $missingCritical -Mutation Remove -EntryPath $criticalPath
    $missingOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $missingCritical) + $verifierArguments) -ShouldSucceed $false -Label 'Missing critical FZConnector source'
    Assert-Condition ($missingOutput -match '(?i)(missing|required|manifest)') 'Missing critical source did not fail for required/membership validation.'

    $protectedPrivateBody = 'SYNTHETIC-PRIVATE-KEY-BODY-DO-NOT-LOG-91bf420b'
    $protectedAssignment = 'contract-assignment-secret-1be8905f'
    $privateKeyBegin = '-----BEGIN ' + 'PRIVATE KEY-----'
    $privateKeyEnd = '-----END ' + 'PRIVATE KEY-----'
    $syntheticKey = "$privateKeyBegin`n$protectedPrivateBody`n$privateKeyEnd`npassword = `"$protectedAssignment`"`n"
    $forbiddenKey = Join-Path $caseRoot 'forbidden-private-key.zip'
    Write-MutatedZip -SourcePackage $valid -OutputPackage $forbiddenKey -Mutation Add -EntryPath "${root}source/TheConnector/cert/test-private-key.pem" -Bytes ([Text.Encoding]::UTF8.GetBytes($syntheticKey))
    $privateOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $forbiddenKey) + $verifierArguments) -ShouldSucceed $false -Label 'Forbidden private-key content'
    Assert-Condition ($privateOutput -match '(?i)(forbidden|private.key|credential|certificate)') 'Private-key fixture did not fail for a forbidden-content rule.'

    $excludedFz = Join-Path $caseRoot 'excluded-fz-residue.zip'
    Write-MutatedZip -SourcePackage $valid -OutputPackage $excludedFz -Mutation Add -EntryPath "${root}source/FZConnector/test_pipe_server/bin/test_pipe_server.exe" -Bytes ([byte[]](0x4D, 0x5A, 0x00, 0x00))
    $excludedOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $excludedFz) + $verifierArguments) -ShouldSucceed $false -Label 'Excluded FZConnector generated residue'
    Assert-Condition ($excludedOutput -match '(?i)(forbidden|bin|executable|PE)') 'Excluded FZ residue did not fail for a forbidden-content rule.'

    # A DLL the release record does not pin is refused, even beside the pinned ones.
    $pinnedFolder = $pinnedEntries[0].Substring(0, $pinnedEntries[0].LastIndexOf('/'))
    $unpinned = Join-Path $caseRoot 'unpinned-dll.zip'
    Write-MutatedZip -SourcePackage $valid -OutputPackage $unpinned -Mutation Add -EntryPath "$pinnedFolder/Unreviewed.dll" -Bytes ([byte[]](0x4D, 0x5A, 0x90, 0x00))
    $unpinnedOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $unpinned) + $verifierArguments) -ShouldSucceed $false -Label 'Unpinned DLL'
    Assert-Condition ($unpinnedOutput -match '(?i)(forbidden|extension|PE)') 'An unpinned DLL did not fail for a forbidden-content rule.'

    # A pinned DLL with one changed byte is refused by its pin.
    $pinnedBytes = [byte[]](Get-ZipEntryBytes -PackagePath $valid -EntryPath $pinnedEntries[0]).Clone()
    $pinnedBytes[$pinnedBytes.Length - 1] = $pinnedBytes[$pinnedBytes.Length - 1] -bxor 1
    $changedPinned = Join-Path $caseRoot 'changed-pinned-dll.zip'
    Write-MutatedZip -SourcePackage $valid -OutputPackage $changedPinned -Mutation Replace -EntryPath $pinnedEntries[0] -Bytes $pinnedBytes
    $changedPinnedOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $changedPinned) + $verifierArguments) -ShouldSucceed $false -Label 'Changed pinned DLL'
    Assert-Condition ($changedPinnedOutput -match '(?i)pinned binary') 'A changed pinned DLL did not fail for its pin.'

    $negativeOutputs = [Collections.Generic.List[string]]::new()
    foreach ($output in @($tamperedOutput, $missingOutput, $privateOutput, $excludedOutput, $unpinnedOutput, $changedPinnedOutput)) { $negativeOutputs.Add($output) }

    # A third-party source archive with one changed byte is refused by its pin.
    foreach ($source in $thirdPartySources) {
        $archiveEntry = "$root$($source.packagePath)"
        $archiveBytes = [byte[]](Get-ZipEntryBytes -PackagePath $valid -EntryPath $archiveEntry).Clone()
        $archiveBytes[$archiveBytes.Length - 1] = $archiveBytes[$archiveBytes.Length - 1] -bxor 1
        $changedArchive = Join-Path $caseRoot "changed-$($source.id).zip"
        Write-MutatedZip -SourcePackage $valid -OutputPackage $changedArchive -Mutation Replace -EntryPath $archiveEntry -Bytes $archiveBytes
        $changedArchiveOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $changedArchive) + $verifierArguments) -ShouldSucceed $false -Label "Changed third-party source $($source.id)"
        Assert-Condition ($changedArchiveOutput -match '(?i)third-party source archive') "A changed $($source.id) archive did not fail for its pin."
        $negativeOutputs.Add($changedArchiveOutput)
    }

    $missingSidecar = Join-Path $caseRoot 'missing-sidecar.zip'
    Copy-Item -LiteralPath $valid -Destination $missingSidecar
    $missingSidecarOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $missingSidecar) + $verifierArguments) -ShouldSucceed $false -Label 'Missing source-package sidecar'
    Assert-Condition ($missingSidecarOutput -match '(?i)sidecar') 'Missing sidecar did not fail for sidecar validation.'
    $negativeOutputs.Add($missingSidecarOutput)

    $badSidecar = Join-Path $caseRoot 'bad-sidecar.zip'
    Copy-Item -LiteralPath $valid -Destination $badSidecar
    [IO.File]::WriteAllText("$badSidecar.sha256", "$('0' * 64) *$([IO.Path]::GetFileName($badSidecar))`n", [Text.UTF8Encoding]::new($false))
    $badSidecarOutput = Invoke-ChildPowerShell -Script $Verifier -Arguments (@('-PackagePath', $badSidecar) + $verifierArguments) -ShouldSucceed $false -Label 'Incorrect source-package sidecar hash'
    Assert-Condition ($badSidecarOutput -match '(?i)(sidecar|hash|sha-?256)') 'Incorrect sidecar hash did not fail for sidecar/hash validation.'
    $negativeOutputs.Add($badSidecarOutput)

    $negativeOutput = $negativeOutputs -join "`n"
    Assert-Condition (-not $negativeOutput.Contains($protectedPrivateBody, [StringComparison]::Ordinal)) 'Verifier output disclosed protected synthetic private-key body.'
    Assert-Condition (-not $negativeOutput.Contains($protectedAssignment, [StringComparison]::Ordinal)) 'Verifier output disclosed protected synthetic assignment value.'

    [pscustomobject]@{
        ConnectorCommit = $connectorCommit
        PositiveCases = 1
        NegativeCases = $negativeOutputs.Count
        ProtectedValuesDisclosed = $false
    }
}

$projectRootResolved = (Resolve-Path -LiteralPath $ProjectRoot -ErrorAction Stop).Path
$fzRootResolved = (Resolve-Path -LiteralPath $FzConnectorRoot -ErrorAction Stop).Path
. (Join-Path $projectRootResolved 'tools\ReleaseIdentity.ps1')
# The generator packages HEAD with HEAD's committed record; the verifier uses
# the working-tree copy. They agree whenever the record is committed.
$identity = Get-ReleaseIdentity -Path (Get-DefaultReleaseIdentityPath -ProjectRoot $projectRootResolved)
$version = [string]$identity.release.version
$packageRootName = "TheConnector-$version-internal-source"
$root = "$packageRootName/"
$fzSource = $identity.fzconnectorSource
$pinnedEntries = [string[]]@($identity.sourcePackage.pinnedBinaries | ForEach-Object { "${root}source/TheConnector/$($_.path)" })
$thirdPartySources = @($identity.sourcePackage.thirdPartySources)
Assert-Condition ($pinnedEntries.Count -gt 0) 'The contract expects at least one pinned binary in the release record.'
$licenseRecords = @((Get-Content -LiteralPath (Join-Path $projectRootResolved 'TheConnectorApp\Licenses\manifest.json') -Raw | ConvertFrom-Json).files)
$expectedRecordCount = $licenseRecords.Count
$expectedComponentCount = Get-LicenseComponentGroupCount -Records $licenseRecords

$generator = Join-Path $projectRootResolved 'tools\New-SourcePackage.ps1'
$verifier = Join-Path $projectRootResolved 'tools\Test-SourcePackage.ps1'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("connector-source-package-test-{0}" -f [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null

try {
    if ($Mode -in @('Generator', 'All')) {
        $result = Test-GeneratorContract -Generator $generator -ProjectRootResolved $projectRootResolved -FzRootResolved $fzRootResolved -TempRoot $tempRoot
        $result | Format-List
        'Source-package generator contract passed.'
    }

    if ($Mode -in @('Verifier', 'All')) {
        $result = Test-VerifierContract -Generator $generator -Verifier $verifier -ProjectRootResolved $projectRootResolved -FzRootResolved $fzRootResolved -TempRoot $tempRoot
        $result | Format-List
        'Source-package verifier contract passed.'
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
