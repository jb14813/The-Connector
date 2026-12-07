[CmdletBinding()]
param([string]$TerminalSourceRoot)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$implementation = Join-Path $repo 'tools/TerminalSourceInput.ps1'
if (-not (Test-Path -LiteralPath $implementation)) { throw 'Archive source validation is missing.' }
. $implementation
$tempRoot = Join-Path $repo ('artifacts/terminal-input-tests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null
$script:passed = 0
$success = $false
function Reject([scriptblock]$Action, [string]$Pattern) {
    try { & $Action } catch { if ($_.Exception.Message -notmatch $Pattern) { throw }; $script:passed++; return }
    throw "Expected rejection: $Pattern"
}
function Write-Json($Value, [string]$Path) { $Value | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $Path -Encoding utf8NoBOM }
try {
    $tiny = New-Item -ItemType Directory -Path (Join-Path $tempRoot 'tiny')
    [IO.File]::WriteAllText((Join-Path $tiny 'a.txt'), 'abc')
    # Literal hand-checked SHA256 vector; accepting changed contents is the break.
    $abcDigest = 'AEE04349B286569B40BA737E2A2B61CDC4C0A93A2F6A982A36817080B9513DEB'
    Assert-TerminalSourceTree -SourceRoot $tiny -ExpectedFileCount 1 -ExpectedTreeSha256 $abcDigest -ExcludedPaths @('excluded.exe') | Out-Null
    $script:passed++
    $prefixRecords = @(
        @{path='a.txt';length=3;sha256='BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD'},
        @{path='a';length=3;sha256='BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD'}
    )
    if ((Get-TerminalTreeDigest $prefixRecords) -cne '31E94CACC8C46442879E311A3FCE221C8F3977371AEC5D98B7E5366E8C009EC7') { throw 'Tree digest must sort ordinal paths, not complete record lines.' }
    $script:passed++
    $packageRoot = New-Item -ItemType Directory -Path (Join-Path $tempRoot 'packages')
    $fixturePackage = Join-Path $packageRoot 'fixture.nupkg'
    [IO.File]::WriteAllText($fixturePackage,'abc')
    $packageLock = Join-Path $tempRoot 'package-lock.json'
    Write-Json @{schemaVersion=1;packages=@(@{id='fixture';version='1.0';path='fixture.nupkg';length=3;sha256='BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD';scope='native'})} $packageLock
    [IO.File]::WriteAllText($fixturePackage,'abd')
    Reject { Assert-TerminalPackages -PackagesRoot $packageRoot -LockPath $packageLock } 'package.*identity'
    [IO.File]::WriteAllText((Join-Path $tiny 'a.txt'), 'abd')
    Reject { Assert-TerminalSourceTree $tiny 1 $abcDigest @() } 'digest'
    [IO.File]::WriteAllText((Join-Path $tiny 'a.txt'), 'abc')
    [IO.File]::WriteAllText((Join-Path $tiny 'extra'), 'extra')
    Reject { Assert-TerminalSourceTree $tiny 1 $abcDigest @() } 'count'
    Remove-Item -LiteralPath (Join-Path $tiny 'extra')
    Remove-Item -LiteralPath (Join-Path $tiny 'a.txt')
    Reject { Assert-TerminalSourceTree $tiny 1 $abcDigest @() } 'count'
    [IO.File]::WriteAllText((Join-Path $tiny 'a.txt'), 'abc')
    [IO.File]::WriteAllBytes((Join-Path $tiny 'excluded.exe'), [byte[]](77,90,0))
    Reject { Assert-TerminalSourceTree $tiny 1 $abcDigest @('excluded.exe') } 'excluded'
    Remove-Item -LiteralPath (Join-Path $tiny 'excluded.exe')
    [IO.File]::WriteAllBytes((Join-Path $tiny 'innocent.txt'), [byte[]](77,90,0))
    Reject { Assert-TerminalSourceTree $tiny 2 $abcDigest @() } 'PE'
    foreach ($bad in @('../bad','a/../bad','/absolute','a\bad','a:b','a//b','a./b','NUL.txt','a|b')) {
        Reject { Assert-TerminalRelativePath $bad } 'path'
    }
    $patchRoot = New-Item -ItemType Directory -Path (Join-Path $tempRoot 'nonrepo')
    [IO.File]::WriteAllText((Join-Path $patchRoot 'test.txt'), "before`n")
    $testPatch = Join-Path $tempRoot 'test.patch'
    [IO.File]::WriteAllText($testPatch, "diff --git a/test.txt b/test.txt`n--- a/test.txt`n+++ b/test.txt`n@@ -1 +1 @@`n-before`n+after`n")
    Invoke-TerminalGitApply -SourceRoot $patchRoot -PatchPath $testPatch -LogPath (Join-Path $tempRoot 'apply.log') -ArchiveMode
    if ([IO.File]::ReadAllText((Join-Path $patchRoot 'test.txt')).Replace("`r`n","`n") -cne "after`n") { throw 'Non-repository patch silently skipped source.' }
    $script:passed++
    [IO.File]::WriteAllText((Join-Path $patchRoot 'test.txt'), "header`n`nbefore`nfooter`n")
    # An empty context line without a leading space occurs in the retained native patch.
    [IO.File]::WriteAllText($testPatch, "diff --git a/test.txt b/test.txt`r`n--- a/test.txt`r`n+++ b/test.txt`r`n@@ -1,4 +1,4 @@`r`n header`r`n`r`n-before`r`n+after`r`n footer`r`n")
    Invoke-TerminalGitApply -SourceRoot $patchRoot -PatchPath $testPatch -LogPath (Join-Path $tempRoot 'apply-crlf.log') -ArchiveMode
    if ([IO.File]::ReadAllText((Join-Path $patchRoot 'test.txt')).Replace("`r`n","`n") -cne "header`n`nafter`nfooter`n") { throw 'Windows-checkout patch did not produce the expected source.' }
    $script:passed++
    if ($TerminalSourceRoot) {
        $archivePath = Join-Path $tempRoot 'upstream.zip'
        & git -C $TerminalSourceRoot archive --format=zip "--output=$archivePath" 5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc
        if ($LASTEXITCODE -ne 0) { throw 'Fixture git archive failed.' }
        $native = Join-Path $tempRoot 'source/Terminal'
        [IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $native)
        $lock = Get-Content (Join-Path $repo 'tools/native-terminal-app/source-archive.lock.json') -Raw | ConvertFrom-Json
        $allFiles = @(Get-ChildItem $native -Recurse -File -Force)
        if ($allFiles.Count -ne 3629 -or $lock.exclusions.Count -ne 14) { throw 'Independent upstream count mismatch.' }
        foreach ($excluded in $lock.exclusions) {
            $file = Get-Item -LiteralPath (Join-Path $native $excluded.path)
            if ($file.Length -ne $excluded.length -or (Get-FileHash $file).Hash -cne $excluded.sha256) { throw 'Independent Git exclusion mismatch.' }
            Remove-Item -LiteralPath $file.FullName
        }
        $connector = Join-Path $tempRoot 'source/TheConnector'
        New-Item -ItemType Directory -Path (Join-Path $connector 'tools') | Out-Null
        Copy-Item -LiteralPath (Join-Path $repo 'tools/native-terminal-app') -Destination (Join-Path $connector 'tools/native-terminal-app') -Recurse
        $payload = @(Get-ChildItem $tempRoot/source -File -Force -Recurse | ForEach-Object {
            @{path=[IO.Path]::GetRelativePath($tempRoot,$_.FullName).Replace('\','/');length=$_.Length;sha256=(Get-FileHash $_.FullName).Hash}
        })
        $manifest = @{schemaVersion=2;formatVersion=2;sources=@{terminal=@{repository=$lock.repository;commit=$lock.commit;tag=$lock.tag;tagObject=$lock.tagObject;root='source/Terminal';fileCount=$lock.fileCount;treeSha256=$lock.treeSha256;exclusions=$lock.exclusions}};payload=$payload}
        $manifestPath = Join-Path $tempRoot 'MANIFEST.json'
        Write-Json $manifest $manifestPath
        Assert-TerminalArchiveInput -SourceRoot $native -SourcePackageManifestPath $manifestPath -ConnectorRoot $connector | Out-Null
        $script:passed++
        Reject { Assert-TerminalArchiveInput $native $manifestPath $repo } 'Connector root'
        $manifest.sources.terminal.commit = '0000000000000000000000000000000000000000'
        Write-Json $manifest $manifestPath
        Reject { Assert-TerminalArchiveInput $native $manifestPath $connector } 'identity'
        $manifest.sources.terminal.commit = $lock.commit
        $manifest.sources.terminal.exclusions[0].sha256 = '0' * 64
        Write-Json $manifest $manifestPath
        Reject { Assert-TerminalArchiveInput $native $manifestPath $connector } 'exclusion'
        $manifest.sources.terminal.exclusions = (Get-Content (Join-Path $repo 'tools/native-terminal-app/source-archive.lock.json') -Raw | ConvertFrom-Json).exclusions
        Write-Json $manifest $manifestPath
        $copiedLock = Join-Path $connector 'tools/native-terminal-app/source-archive.lock.json'
        $changedLock = Get-Content $copiedLock -Raw | ConvertFrom-Json
        $changedLock.exclusions[0].sha256 = '0' * 64
        Write-Json $changedLock $copiedLock
        $manifest.sources.terminal.exclusions = $changedLock.exclusions
        $record = $manifest.payload | Where-Object path -EQ 'source/TheConnector/tools/native-terminal-app/source-archive.lock.json'
        $record.length = (Get-Item $copiedLock).Length; $record.sha256 = (Get-FileHash $copiedLock).Hash
        Write-Json $manifest $manifestPath
        Reject { Assert-TerminalArchiveInput $native $manifestPath $connector } 'independent'
        Copy-Item (Join-Path $repo 'tools/native-terminal-app/source-archive.lock.json') $copiedLock -Force
        $record.length = (Get-Item $copiedLock).Length; $record.sha256 = (Get-FileHash $copiedLock).Hash
        $manifest.sources.terminal.exclusions = (Get-Content $copiedLock -Raw | ConvertFrom-Json).exclusions
        Write-Json $manifest $manifestPath
        $patch = Join-Path $connector 'tools/native-terminal-app/connector-task6.patch'
        Add-Content -LiteralPath $patch -Value 'tampered'
        Reject { Assert-TerminalConnectorInput $patch $connector $manifestPath } 'payload'
        $manifest.payload += @{path='../escape';length=0;sha256='0'*64}
        Write-Json $manifest $manifestPath
        Reject { Assert-TerminalArchiveInput $native $manifestPath $connector } 'path'
        # Supplied invalid archive must not fall back to a valid Git checkout, or create build outputs.
        $out = Join-Path $repo ('artifacts/rejected-build-' + [Guid]::NewGuid().ToString('N'))
        Reject { & "$repo/tools/native-terminal-app/build-release.ps1" -SourceRoot $TerminalSourceRoot -OutputRoot $out -Revision $lock.commit -SourcePackageManifestPath $manifestPath } 'Illegal source path'
        Reject { & "$repo/tools/native-terminal/build-from-source.ps1" -SourceRoot $TerminalSourceRoot -OutputRoot $out -Revision $lock.commit -SourcePackageManifestPath $manifestPath } 'Illegal source path'
        if (Test-Path $out) { throw 'Failed validation created build output.' }
        Invoke-TerminalGitApply -SourceRoot $native -PatchPath "$repo/tools/native-terminal/connector-host.patch" -LogPath (Join-Path $tempRoot 'legacy-patch.log') -ArchiveMode
        $legacyPostimages = @{
            'src/cascadia/TerminalControl/HwndTerminal.cpp'='B70F51DFE7CDAD4F5675D12D0096E504AD8FF47B37ACDFC0F5BBC14CCFA3AEF6'
            'src/cascadia/TerminalControl/HwndTerminal.hpp'='554BB997FCBC97D6E65BF4F9E8AAF5A1C69EDB44FA807141BD2ECAA5C96A17F0'
            'src/cascadia/WpfTerminalControl/NativeMethods.cs'='CC729477E3F42D384269CEA9FF91AAD24987F2BD4F3290459A953E112D3CECED'
            'src/cascadia/WpfTerminalControl/TerminalContainer.cs'='C07CECF97775B1EC94553B23C0FC1A829E4F6FBB83B10B6DC0C91C94CEBD46D5'
            'src/cascadia/WpfTerminalControl/TerminalControl.xaml.cs'='03105F70FB46D02817EEC858A1A28B43AA072068F789630E4FE5FD42D63F1703'
        }
        foreach ($path in $legacyPostimages.Keys) {
            $bytes=[Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText((Join-Path $native $path)).Replace("`r`n","`n"))
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $legacyPostimages[$path]) { throw "Legacy postimage differs: $path" }
            $script:passed++
        }
        $fullNative = Join-Path $tempRoot 'full-native'
        [IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $fullNative)
        $appLock = Get-Content "$repo/tools/native-terminal-app/source.lock.json" -Raw | ConvertFrom-Json
        foreach ($overlay in $appLock.overlays) {
            Copy-Item -LiteralPath (Join-Path "$repo/tools/native-terminal-app" $overlay.input) -Destination (Join-Path $fullNative $overlay.target)
        }
        foreach ($patchRecord in $appLock.patches) {
            Invoke-TerminalGitApply -SourceRoot $fullNative -PatchPath (Join-Path "$repo/tools/native-terminal-app" $patchRecord.input) -LogPath (Join-Path $tempRoot ($patchRecord.input + '.log')) -ArchiveMode
            foreach ($output in $patchRecord.outputs) {
                $bytes=[Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText((Join-Path $fullNative $output.path)).Replace("`r`n","`n"))
                if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $output.sha256Lf) { throw "Full app ordered archive postimage differs: $($output.path)" }
            }
            $script:passed++
        }
        Assert-TerminalPackages -PackagesRoot (Join-Path $TerminalSourceRoot 'packages') -LockPath "$repo/tools/native-terminal-app/build-dependencies.lock.json" -IncludeWpf
    }
    Write-Host "PASS: $script:passed native source-input checks."
    $success = $true
} finally {
    $allowed = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
    if (-not ([IO.Path]::GetFullPath($tempRoot)).StartsWith($allowed,[StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe test cleanup.' }
    if ($success) { Remove-Item -LiteralPath $tempRoot -Recurse -Force }
    else { Write-Host "Failure evidence retained: $tempRoot" }
}
