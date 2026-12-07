[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$fixture = Join-Path $repo ('artifacts/task3-manifest/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$fixture/runtime" -Force | Out-Null
$producer = "$PSScriptRoot/../native-terminal-app/New-AuthenticatedRuntimeManifest.ps1"
# The pinned NuGet fixture lives under a versioned artifacts folder (currently
# artifacts/native-shell-7.8.0); find it by name and require its exact bytes.
$publisherSha256 = '8DDC8CC04298FA08277EFDCA35373EB158F0C95F5BB1B15EFCAB2B62952028F6'
$publisher = Get-ChildItem -LiteralPath "$repo/artifacts" -Recurse -Filter 'nuget-7.0.1.exe' -File |
    Where-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash -ceq $publisherSha256 } |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $publisher) { throw "ASSERT: pinned fixture nuget-7.0.1.exe (SHA-256 $publisherSha256) was not found under $repo/artifacts" }
[IO.File]::WriteAllBytes("$fixture/runtime/data.json", [byte[]](1,2,3,4))
[IO.File]::WriteAllText("$fixture/roles.json", '[{"path":"data.json","trustRole":"hash-only-resource","origin":"fixture data","licenseStatus":"fixture-only"}]')
& $producer -RuntimeRoot "$fixture/runtime" -PublisherImage $publisher -Version '7.9.0.2' -Classification "$fixture/roles.json"
if (-not (Test-Path -LiteralPath "$fixture/runtime/runtime-manifest.json")) { throw 'ASSERT: authenticated schema2 inventory was not produced' }
$manifest = Get-Content "$fixture/runtime/runtime-manifest.json" -Raw | ConvertFrom-Json
if ($manifest.schemaVersion -ne 2 -or $manifest.files[0].trustRole -cne 'hash-only-resource' -or $manifest.files[0].signerIdentity -cne 'not-required' -or $manifest.files[0].sha256 -cne '9F64A747E1B97F131FABB6B447296C9B6F0201E79FB3C5356E6C77E89B6A806A') { throw 'ASSERT: incorrect canonical schema2 resource identity' }
'PASS: actual producer emits strict schema2 canonical resource inventory.'
$verifier = "$PSScriptRoot/../native-terminal-app/Test-RuntimeManifest.ps1"
& $verifier -RuntimeRoot "$fixture/runtime" -ManifestPath "$fixture/runtime/runtime-manifest.json" -PublisherImage $publisher
function Assert-BuildRejection([scriptblock]$action, [string]$label) {
    $rejected = $false
    try { & $action } catch { $rejected = $true }
    if (-not $rejected) { throw "ASSERT: $label accepted" }
    "PASS rejection: $label"
}
Assert-BuildRejection { & $producer -RuntimeRoot "$fixture/runtime" -PublisherImage $publisher -Version '7.9.0.2' -Classification "$fixture/roles.json" } 'frozen manifest overwrite'
[IO.File]::WriteAllText("$fixture/runtime/extra.json", '{}')
Assert-BuildRejection { & $verifier -RuntimeRoot "$fixture/runtime" -ManifestPath "$fixture/runtime/runtime-manifest.json" -PublisherImage $publisher } 'unclassified extra runtime input'
# The audited upstream inputs are the ones the Connector ships: read them from
# the staged runtime payload (the earlier native build folder under artifacts
# was cleaned) and require each file's exact bytes as recorded in that
# payload's authenticated manifest.
$stock = "$repo/Testing_env/TheConnector/terminal"
$stockRecords = (Get-Content -LiteralPath "$stock/runtime-manifest.json" -Raw | ConvertFrom-Json).files
function Get-AuditedStockFile([string]$relative) {
    $record = $stockRecords | Where-Object { $_.path.Replace('\', '/') -ceq $relative }
    $full = Join-Path $stock $relative
    if (-not $record -or -not (Test-Path -LiteralPath $full) -or (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash -cne $record.sha256) {
        throw "ASSERT: audited upstream fixture $relative is missing or differs from its record in $stock/runtime-manifest.json"
    }
    $full
}
foreach ($mode in @('vendor','wrong-owner','theme','fake-unsigned','catalog-data')) {
    $runtime = "$fixture/$mode"
    New-Item -ItemType Directory -Path $runtime | Out-Null
    $role = 'vendor-signed'; $path = 'vendor.dll'; $license = 'fixture-only'
    $inputFile = Get-AuditedStockFile 'Microsoft.UI.Xaml.dll'
    if ($mode -eq 'wrong-owner') { $role = 'connector-owned' }
    if ($mode -in @('theme','fake-unsigned')) { $role = 'approved-unsigned'; $path = 'TerminalThemeHelpers.dll'; $license = 'redistribution-unverified-owner-testing-only'; $inputFile = Get-AuditedStockFile 'TerminalThemeHelpers.dll' }
    if ($mode -eq 'fake-unsigned') { $path = 'other.dll' }
    if ($mode -eq 'catalog-data') { $role = 'hash-only-resource'; $path = 'NoiseAsset.png'; $inputFile = Get-AuditedStockFile 'Microsoft.UI.Xaml/Assets/NoiseAsset_256x256_PNG.png' }
    Copy-Item -LiteralPath $inputFile -Destination "$runtime/$path"
    @(@{path=$path; trustRole=$role; origin='isolated audited upstream fixture'; licenseStatus=$license}) | ConvertTo-Json -AsArray | Set-Content -LiteralPath "$fixture/$mode-roles.json" -Encoding utf8NoBOM
    $produce = { & $producer -RuntimeRoot $runtime -PublisherImage $publisher -Version '7.9.0.2' -Classification "$fixture/$mode-roles.json" }
    if ($mode -in @('wrong-owner','fake-unsigned')) { Assert-BuildRejection $produce $mode }
    else {
        & $produce
        & $verifier -RuntimeRoot $runtime -ManifestPath "$runtime/runtime-manifest.json" -PublisherImage $publisher
        $record = (Get-Content "$runtime/runtime-manifest.json" -Raw | ConvertFrom-Json).files[0]
        if ($mode -eq 'vendor' -and $record.signerIdentity -notmatch '^sha256:[A-F0-9]{64}$') { throw 'ASSERT: vendor leaf not pinned by DER hash' }
        if ($mode -eq 'catalog-data' -and $record.signerIdentity -cne 'not-required') { throw 'ASSERT: machine catalog leaked into authorization' }
        "PASS: $mode actual source-linked build/runtime validation"
    }
}
