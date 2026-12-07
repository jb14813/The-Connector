# Loads and validates docs/compliance/release-identity.json, the one reviewed
# record of the release the compliance tools check. Every release-specific
# value lives there: version, tag, commit, tag time, artifact identities, stage
# digests, the FZConnector source pin and the source-package exceptions. A new
# release updates that record instead of relabelling the tools. Counts that
# follow from other reviewed files, such as the license records and components,
# are derived where they are used.
#
# Dot-source this file; it defines functions only. It needs PowerShell 7.5 or
# later for ConvertFrom-Json -DateKind.

Set-StrictMode -Version Latest

function Get-DefaultReleaseIdentityPath {
    param([Parameter(Mandatory)][string]$ProjectRoot)

    Join-Path $ProjectRoot 'docs\compliance\release-identity.json'
}

function Assert-ReleaseIdentityField {
    param([bool]$Condition, [string]$Message)

    if (-not $Condition) {
        throw "Release identity: $Message"
    }
}

# True for a package-relative path that stays inside the package: forward
# slashes, no root, no drive, no empty or dot segments.
function Test-ReleaseIdentityRelativePath {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    if ($Path.Contains('\') -or $Path.StartsWith('/') -or $Path -match '^[A-Za-z]:') { return $false }
    foreach ($segment in $Path.Split('/')) {
        if ([string]::IsNullOrEmpty($segment) -or $segment -eq '.' -or $segment -eq '..') { return $false }
    }
    $true
}

function Get-ReleaseIdentity {
    param([Parameter(Mandatory)][string]$Path)

    $resolved = (Resolve-Path -LiteralPath $Path -ErrorAction Stop).Path
    # -DateKind String keeps the tag timestamp exactly as it is written.
    $identity = Get-Content -LiteralPath $resolved -Raw | ConvertFrom-Json -DateKind String
    $sha256 = '^[A-F0-9]{64}$'
    $fourPart = '^\d+\.\d+\.\d+\.\d+$'

    Assert-ReleaseIdentityField ([int]$identity.schemaVersion -eq 1) 'schemaVersion must be 1.'

    $release = $identity.release
    Assert-ReleaseIdentityField ([string]$release.version -match '^\d+\.\d+\.\d+$') 'release.version must have three parts.'
    Assert-ReleaseIdentityField ([string]$release.sourceTag -ceq "v$($release.version)") 'release.sourceTag must be v followed by release.version.'
    Assert-ReleaseIdentityField ([string]$release.sourceCommit -cmatch '^[0-9a-f]{40}$') 'release.sourceCommit must be a full commit id.'
    Assert-ReleaseIdentityField ([string]$release.tagTimestamp -match '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.0000000Z$') 'release.tagTimestamp must be a UTC round-trip timestamp.'
    Assert-ReleaseIdentityField ([string]$release.sourceUrl -match '^https://') 'release.sourceUrl must be an https URL.'

    $stage = $identity.stage
    Assert-ReleaseIdentityField ([int]$stage.files -gt 0 -and [string]$stage.sha256 -cmatch $sha256) 'stage.files and stage.sha256 are required.'
    Assert-ReleaseIdentityField ([int]$stage.fzconnectorFiles -gt 0 -and [string]$stage.fzconnectorSha256 -cmatch $sha256) 'stage.fzconnectorFiles and stage.fzconnectorSha256 are required.'

    foreach ($key in @('connector', 'installer', 'fzconnector')) {
        $artifact = $identity.artifacts.$key
        Assert-ReleaseIdentityField ($null -ne $artifact) "artifacts.$key is required."
        Assert-ReleaseIdentityField (-not [string]::IsNullOrWhiteSpace([string]$artifact.name)) "artifacts.$key.name is required."
        Assert-ReleaseIdentityField (Test-ReleaseIdentityRelativePath ([string]$artifact.releasePath)) "artifacts.$key.releasePath must be a relative path."
        Assert-ReleaseIdentityField ([string]$artifact.version -match $fourPart) "artifacts.$key.version must have four parts."
        Assert-ReleaseIdentityField ([string]$artifact.sha256 -cmatch $sha256) "artifacts.$key.sha256 must be an upper-case SHA-256."
    }
    # The Connector executable is the release itself.
    Assert-ReleaseIdentityField ([string]$identity.artifacts.connector.version -ceq "$($release.version).0") 'artifacts.connector.version must be release.version with a fourth part of 0.'

    $fz = $identity.fzconnectorSource
    Assert-ReleaseIdentityField ([string]$fz.remote -match '^https://') 'fzconnectorSource.remote must be an https URL.'
    Assert-ReleaseIdentityField (-not [string]::IsNullOrWhiteSpace([string]$fz.tag)) 'fzconnectorSource.tag is required.'
    Assert-ReleaseIdentityField ([string]$fz.commit -cmatch '^[0-9a-f]{40}$') 'fzconnectorSource.commit must be a full commit id.'
    Assert-ReleaseIdentityField ([int]$fz.trackedFiles - [int]$fz.excludedFiles -eq [int]$fz.packagedFiles -and [int]$fz.packagedFiles -gt 0) 'fzconnectorSource counts must satisfy tracked - excluded = packaged.'
    Assert-ReleaseIdentityField (@($fz.excludedRoots).Count -gt 0) 'fzconnectorSource.excludedRoots is required.'

    $package = $identity.sourcePackage
    Assert-ReleaseIdentityField ([int]$package.manualOoxmlEntries -gt 0) 'sourcePackage.manualOoxmlEntries is required.'
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($binary in @($package.pinnedBinaries)) {
        Assert-ReleaseIdentityField (Test-ReleaseIdentityRelativePath ([string]$binary.path)) "pinned binary path must be relative: $($binary.path)"
        Assert-ReleaseIdentityField ([string]$binary.sha256 -cmatch $sha256) "pinned binary needs an upper-case SHA-256: $($binary.path)"
        Assert-ReleaseIdentityField (-not [string]::IsNullOrWhiteSpace([string]$binary.reason)) "pinned binary needs a reason: $($binary.path)"
        Assert-ReleaseIdentityField ($seen.Add([string]$binary.path)) "pinned binary listed twice: $($binary.path)"
    }
    foreach ($source in @($package.thirdPartySources)) {
        Assert-ReleaseIdentityField ([string]$source.id -cmatch '^[a-z0-9-]+$') "third-party source id must be lower-case letters, digits and hyphens: $($source.id)"
        foreach ($field in @('name', 'version', 'license', 'fileName', 'decision')) {
            Assert-ReleaseIdentityField (-not [string]::IsNullOrWhiteSpace([string]$source.$field)) "third-party source $($source.id) needs $field."
        }
        Assert-ReleaseIdentityField ([string]$source.fileName -notmatch '[\\/]') "third-party source $($source.id) fileName must be a bare file name."
        Assert-ReleaseIdentityField ([string]$source.packagePath -ceq "third-party/$($source.id)/$($source.fileName)") "third-party source $($source.id) packagePath must be third-party/<id>/<fileName>."
        Assert-ReleaseIdentityField ([string]$source.url -match '^https://') "third-party source $($source.id) url must be https."
        Assert-ReleaseIdentityField ([long]$source.bytes -gt 0 -and [string]$source.sha256 -cmatch $sha256) "third-party source $($source.id) needs bytes and an upper-case SHA-256."
        Assert-ReleaseIdentityField ($seen.Add([string]$source.packagePath)) "third-party source listed twice: $($source.id)"
        # Optional: executables inside the archive, allowed only by exact
        # member path and SHA-256.
        $nested = $source.PSObject.Properties['nestedExecutables']
        if ($null -ne $nested) {
            foreach ($member in @($nested.Value)) {
                Assert-ReleaseIdentityField (Test-ReleaseIdentityRelativePath ([string]$member.path)) "third-party source $($source.id) nested executable path must be relative: $($member.path)"
                Assert-ReleaseIdentityField ([string]$member.sha256 -cmatch $sha256) "third-party source $($source.id) nested executable needs an upper-case SHA-256: $($member.path)"
            }
        }
    }
    # Optional: tests the extracted-source run leaves out because their
    # fixtures cannot be packaged. Each names a plain trait and a reason.
    $exclusions = $package.PSObject.Properties['extractedTestExclusions']
    if ($null -ne $exclusions) {
        foreach ($exclusion in @($exclusions.Value)) {
            Assert-ReleaseIdentityField ([string]$exclusion.trait -cmatch '^[A-Za-z][A-Za-z0-9]*$' -and [string]$exclusion.value -cmatch '^[A-Za-z][A-Za-z0-9]*$') "extracted test exclusion needs a plain trait name and value: $($exclusion.trait)=$($exclusion.value)"
            Assert-ReleaseIdentityField (-not [string]::IsNullOrWhiteSpace([string]$exclusion.reason)) "extracted test exclusion $($exclusion.trait)=$($exclusion.value) needs a reason."
        }
    }

    $identity
}

# The dotnet test filter that leaves out the recorded exclusions, or $null
# when the record lists none.
function Get-ExtractedTestFilter {
    param([Parameter(Mandatory)][object]$Identity)

    $exclusions = $Identity.sourcePackage.PSObject.Properties['extractedTestExclusions']
    if ($null -eq $exclusions) { return $null }
    $clauses = @($exclusions.Value | ForEach-Object { "$($_.trait)!=$($_.value)" })
    if ($clauses.Count -eq 0) { return $null }
    $clauses -join '&'
}

# The license manifest groups its file records into component/version
# identities; the SBOM tools make one component per group. Case-insensitive,
# like the Group-Object call the generators use.
function Get-LicenseComponentGroupCount {
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Records)

    @($Records | Group-Object -Property { "$($_.component)`0$($_.version)" }).Count
}
