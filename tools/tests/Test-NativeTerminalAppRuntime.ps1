[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$verifier = Join-Path $repo 'tools/native-terminal-app/Test-RuntimeManifest.ps1'
$testRoot = Join-Path $repo ('artifacts/native-terminal-runtime-tests/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$fixtureInput = Join-Path $env:WINDIR 'System32/kernel32.dll'
$signed = Get-AuthenticodeSignature -LiteralPath $fixtureInput
$identity = if ($signed.SignerCertificate) { 'sha1:' + $signed.SignerCertificate.Thumbprint } else { 'unsigned' }
$passed = 0
function New-Fixture([string]$name) {
    $directory = Join-Path $testRoot $name
    New-Item -ItemType Directory -Path $directory | Out-Null
    $runtime = Join-Path $directory 'runtime'
    New-Item -ItemType Directory -Path $runtime | Out-Null
    Copy-Item -LiteralPath $fixtureInput -Destination (Join-Path $runtime 'fixture.dll')
    $file = Get-Item -LiteralPath (Join-Path $runtime 'fixture.dll')
    $manifest = [ordered]@{
        schemaVersion = 1; connectorVersion = '7.9.0.1'
        upstreamCommit = '5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc'
        files = @([ordered]@{ path = 'fixture.dll'; bytes = $file.Length
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            machine = 'x64'; origin = 'isolated Windows fixture'
            signerIdentity = $identity; licenseStatus = 'fixture-only' })
    }
    return @{ Root = $runtime; ManifestPath = (Join-Path $directory 'runtime-manifest.json'); Manifest = $manifest }
}
function Invoke-Fixture($fixture) {
    $fixture.Manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $fixture.ManifestPath -Encoding utf8NoBOM
    & $verifier -RuntimeRoot $fixture.Root -ManifestPath $fixture.ManifestPath
    if ($LASTEXITCODE -ne 0) { throw "Verifier exited $LASTEXITCODE" }
}
function Expect-Rejection([string]$name, [scriptblock]$mutation) {
    $fixture = New-Fixture $name
    & $mutation $fixture
    $rejected = $false
    try { Invoke-Fixture $fixture }
    catch { $rejected = $true; Write-Host "PASS rejection [$name]: $($_.Exception.Message)" }
    if (-not $rejected) { throw "Invalid fixture accepted: $name" }
    $script:passed++
}

$valid = New-Fixture 'valid'
Invoke-Fixture $valid
Write-Host 'PASS valid exact x64 fixture'
$passed++
Expect-Rejection 'missing' { param($f) Remove-Item -LiteralPath (Join-Path $f.Root 'fixture.dll') }
Expect-Rejection 'extra' { param($f) Copy-Item -LiteralPath $fixtureInput -Destination (Join-Path $f.Root 'extra.dll') }
Expect-Rejection 'modified' { param($f) Add-Content -LiteralPath (Join-Path $f.Root 'fixture.dll') -Value 'modified' }
Expect-Rejection 'same-size-modified' { param($f) $path = Join-Path $f.Root 'fixture.dll'; $bytes = [IO.File]::ReadAllBytes($path); $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 1; [IO.File]::WriteAllBytes($path,$bytes) }
Expect-Rejection 'traversal' { param($f) $f.Manifest.files[0].path = '../fixture.dll' }
Expect-Rejection 'schema-string' { param($f) $f.Manifest.schemaVersion = '1' }
Expect-Rejection 'absolute' { param($f) $f.Manifest.files[0].path = $fixtureInput }
Expect-Rejection 'duplicate-case' { param($f) $copy = [ordered]@{}; foreach ($key in $f.Manifest.files[0].Keys) { $copy[$key] = $f.Manifest.files[0][$key] }; $copy.path = 'FIXTURE.DLL'; $f.Manifest.files += $copy }
Expect-Rejection 'wrong-architecture' { param($f) $f.Manifest.files[0].machine = 'arm64' }
Expect-Rejection 'wrong-signer' { param($f) $f.Manifest.files[0].signerIdentity = 'sha1:0000000000000000000000000000000000000000' }
Expect-Rejection 'data-disguised-dll' { param($f) Set-Content -LiteralPath (Join-Path $f.Root 'fixture.dll') -Value 'not a PE'; $file = Get-Item -LiteralPath (Join-Path $f.Root 'fixture.dll'); $f.Manifest.files[0].bytes = $file.Length; $f.Manifest.files[0].sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; $f.Manifest.files[0].machine = 'none' }
Expect-Rejection 'symbols' { param($f) Rename-Item -LiteralPath (Join-Path $f.Root 'fixture.dll') -NewName 'fixture.pdb'; $f.Manifest.files[0].path = 'fixture.pdb' }
Expect-Rejection 'build-archive' { param($f) Rename-Item -LiteralPath (Join-Path $f.Root 'fixture.dll') -NewName 'fixture.zip'; $f.Manifest.files[0].path = 'fixture.zip' }
Expect-Rejection 'reparse-escape' {
    param($f)
    $outside = Join-Path (Split-Path $f.Root -Parent) 'outside'
    New-Item -ItemType Directory -Path $outside | Out-Null
    Copy-Item -LiteralPath $fixtureInput -Destination (Join-Path $outside 'fixture.dll')
    New-Item -ItemType Junction -Path (Join-Path $f.Root 'escape') -Target $outside | Out-Null
    $f.Manifest.files[0].path = 'escape/fixture.dll'
}
Write-Host "PASS $passed runtime-manifest fixtures. Evidence directory: $testRoot"

$measure = Join-Path $repo 'tools/native-terminal-app/Measure-ReleaseSize.ps1'
$payload = Join-Path $testRoot 'measurement-payload'
New-Item -ItemType Directory -Path $payload,(Join-Path $payload 'terminal'),(Join-Path $payload 'fzconnector') | Out-Null
foreach ($relative in @('app.dll','terminal/fixture.dll','fzconnector/fixture.dll')) {
    Copy-Item -LiteralPath $fixtureInput -Destination (Join-Path $payload $relative)
}
$report = Join-Path $testRoot 'size.json'
& $measure -BaselineRoot $payload -ReleaseRoot $payload -OutputPath $report
$size = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if ($size.release.companion.fileCount -ne 1 -or $size.release.appExcludingFz.fileCount -ne 2 -or $size.release.complete.fileCount -ne 3) { throw 'Incorrect measurement partition counts.' }
$length = (Get-Item -LiteralPath $fixtureInput).Length
if ($size.release.complete.rawBytes -ne 3 * $length -or $size.release.appExcludingFz.rawBytes -ne 2 * $length -or $size.release.companion.rawBytes -ne $length) { throw 'Incorrect raw-byte totals.' }
if ($size.release.complete.zipSha256 -ne $size.baseline.complete.zipSha256) { throw 'ZIP measurement is not deterministic for identical inputs.' }
Write-Host 'PASS measurement partitions, bytes, and deterministic ZIP identity.'

# Exercise the real invocation helper against installed MSBuild, with a project
# whose unapproved defaults expose omitted global toolset/SDK/compiler pins.
# Import function definitions only, avoiding the full native build's side effects.
$buildScript = Join-Path $repo 'tools/native-terminal-app/build-release.ps1'
$buildAst = [Management.Automation.Language.Parser]::ParseFile($buildScript,[ref]$null,[ref]$null)
foreach ($name in @('Invoke-Checked','Invoke-NativeMsbuild','Assert-NativeToolSelection')) {
    $definition = $buildAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name },$true)
    if ($definition) { . ([scriptblock]::Create($definition.Extent.Text)) }
}
$lock = Get-Content (Join-Path $repo 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
$selectionProject = Join-Path $testRoot 'selection.proj'
@'
<Project>
  <PropertyGroup>
    <VCToolsVersion Condition="'$(VCToolsVersion)'==''">unapproved-default</VCToolsVersion>
    <WindowsTargetPlatformVersion Condition="'$(WindowsTargetPlatformVersion)'==''">unapproved-default</WindowsTargetPlatformVersion>
    <CLToolPath Condition="'$(CLToolPath)'==''">unapproved-compiler</CLToolPath>
    <CLToolExe Condition="'$(CLToolExe)'==''">wrong.exe</CLToolExe>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $selectionProject -Encoding utf8NoBOM
$selectionLog = Join-Path $testRoot 'effective-selection.json'
Invoke-NativeMsbuild @($selectionProject,'-getProperty:VCToolsVersion,WindowsTargetPlatformVersion,CLToolPath,CLToolExe') $selectionLog
$selected = (Get-Content -LiteralPath $selectionLog -Raw | ConvertFrom-Json).Properties
if ($selected.VCToolsVersion -ne '14.44.35207') { throw "Unpinned effective compiler toolset: $($selected.VCToolsVersion)" }
if ($selected.WindowsTargetPlatformVersion -ne '10.0.22621.0') { throw "Unpinned effective SDK: $($selected.WindowsTargetPlatformVersion)" }
$expectedCompiler = 'C:/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/VC/Tools/MSVC/14.44.35207/bin/HostX86/x64/cl.exe'
if ([IO.Path]::GetFullPath((Join-Path $selected.CLToolPath $selected.CLToolExe)) -ne [IO.Path]::GetFullPath($expectedCompiler)) { throw 'Effective compiler differs from checked input.' }
Write-Host 'PASS real MSBuild evaluation overrides unapproved toolset/SDK/compiler defaults.'
$selected | Add-Member -NotePropertyName WindowsSdkDir -NotePropertyValue 'C:/Program Files (x86)/Windows Kits/10/'
Assert-NativeToolSelection $selected
foreach ($case in @(
    @{ Field='VCToolsVersion'; Value='99.0.0' },
    @{ Field='WindowsTargetPlatformVersion'; Value='10.0.99999.0' },
    @{ Field='CLToolPath'; Value='C:/unapproved-compiler' },
    @{ Field='CLToolExe'; Value='wrong.exe' },
    @{ Field='WindowsSdkDir'; Value='C:/unapproved-sdk/' })) {
    $wrongSelection = $selected | ConvertTo-Json | ConvertFrom-Json
    $wrongSelection.($case.Field) = $case.Value
    $rejected = $false
    try { Assert-NativeToolSelection $wrongSelection }
    catch { $rejected = $true }
    if (-not $rejected) { throw "Effective selection drift accepted: $($case.Field)" }
}
Write-Host 'PASS effective tool selection accepts checked identities and rejects five drift cases.'
