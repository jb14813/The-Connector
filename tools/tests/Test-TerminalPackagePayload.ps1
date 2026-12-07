[CmdletBinding()]
param([string]$TerminalSourceRoot)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repo 'tools/TerminalSourceInput.ps1')
$tempRoot = Join-Path $repo ('artifacts/terminal-package-tests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null
$success = $false
$script:passed = 0
function Reject-Payload([scriptblock]$Action, [string]$Pattern) {
    try { & $Action } catch { if ($_.Exception.Message -notmatch $Pattern) { throw }; $script:passed++; return }
    throw "Expected package rejection: $Pattern"
}
try {
    $packages = Join-Path $tempRoot 'packages'
    $primary = Join-Path $packages 'Fixture.1.0.0'
    New-Item -ItemType Directory -Path $primary | Out-Null
    $archivePath = Join-Path $primary 'Fixture.1.0.0.nupkg'
    # Independent real ZIP fixture. Tests hold its bytes constant and alter only
    # files consumed from the extracted package; archive-only checks miss these.
    $entries = [ordered]@{
        'Fixture.nuspec'='<package><metadata><id>Fixture</id><version>1.0.0</version></metadata></package>'
        '_rels/.rels'='<Relationships />'
        '[Content_Types].xml'='<Types />'
        'package/services/metadata/core-properties/0123456789abcdef0123456789abcdef.psmdcp'='<properties />'
        'include/fixture.h'='#define FIXTURE 1'
        'lib/fixture.lib'='fixture library'
        'runtimes/win-x64/native/fixture.dll'='fixture runtime'
        'build/Fixture.targets'='<Project />'
        'LICENSE%20notice.txt'='fixture notice'
        '.signature.p7s'='fixture signature bytes'
    }
    $zip=[IO.Compression.ZipFile]::Open($archivePath,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $entries.GetEnumerator()) {
            $writer=[IO.StreamWriter]::new($zip.CreateEntry($entry.Key).Open(),[Text.UTF8Encoding]::new($false))
            try { $writer.Write($entry.Value) } finally { $writer.Dispose() }
            if ($entry.Key -in @('Fixture.nuspec','_rels/.rels','[Content_Types].xml') -or $entry.Key.StartsWith('package/')) { continue }
            $loose=Join-Path $primary ([Uri]::UnescapeDataString($entry.Key))
            New-Item -ItemType Directory -Path (Split-Path $loose -Parent) -Force | Out-Null
            [IO.File]::WriteAllText($loose,$entry.Value,[Text.UTF8Encoding]::new($false))
        }
    } finally { $zip.Dispose() }
    $archiveHash=(Get-FileHash -LiteralPath $archivePath).Hash
    $lockPath=Join-Path $tempRoot 'build-dependencies.lock.json'
    @{schemaVersion=1;packages=@(@{id='Fixture';version='1.0.0';path='Fixture.1.0.0/Fixture.1.0.0.nupkg';length=(Get-Item $archivePath).Length;sha256=$archiveHash;scope='native'})} |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $lockPath -Encoding utf8NoBOM
    Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath
    $script:passed++
    foreach ($name in @('include/fixture.h','lib/fixture.lib','runtimes/win-x64/native/fixture.dll','build/Fixture.targets','.signature.p7s')) {
        [IO.File]::WriteAllText((Join-Path $primary $name),'changed input')
        Reject-Payload { Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath } 'package.*payload.*(mismatch|differs)'
        [IO.File]::WriteAllText((Join-Path $primary $name),$entries[$name])
    }
    $header=Join-Path $primary 'include/fixture.h'
    Remove-Item -LiteralPath $header
    Reject-Payload { Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath } 'package.*payload.*missing'
    [IO.File]::WriteAllText($header,$entries['include/fixture.h'])
    $extra=Join-Path $primary 'include/extra.h'
    [IO.File]::WriteAllText($extra,'unexpected header')
    Reject-Payload { Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath } 'package.*payload.*extra'
    Remove-Item -LiteralPath $extra
    # NuGet's lowercase global cache is also consumed by restore/managed builds.
    $cache=Join-Path $packages 'fixture/1.0.0'
    New-Item -ItemType Directory -Path (Split-Path $cache -Parent) | Out-Null
    Copy-Item -LiteralPath $primary -Destination $cache -Recurse
    [IO.File]::WriteAllText((Join-Path $cache 'fixture.nuspec'),$entries['Fixture.nuspec'])
    [IO.File]::WriteAllText((Join-Path $cache '.nupkg.metadata'),'{"version":2,"contentHash":"fixture","source":"fixture"}')
    [IO.File]::WriteAllText((Join-Path $cache 'fixture.1.0.0.nupkg.sha512'),[Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($archivePath))))
    Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath
    $script:passed++
    [IO.File]::WriteAllText((Join-Path $cache 'lib/fixture.lib'),'modified cache library')
    Reject-Payload { Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath } 'package.*payload.*(mismatch|differs)'
    [IO.File]::WriteAllText((Join-Path $cache 'lib/fixture.lib'),$entries['lib/fixture.lib'])
    Remove-Item -LiteralPath (Join-Path $cache 'fixture.nuspec')
    Reject-Payload { Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath } 'package.*payload.*missing'
    [IO.File]::WriteAllText((Join-Path $cache 'fixture.nuspec'),$entries['Fixture.nuspec'])
    [IO.File]::WriteAllText((Join-Path $cache 'untracked.dll'),'extra cache binary')
    Reject-Payload { Assert-TerminalPackages -PackagesRoot $packages -LockPath $lockPath } 'package.*payload.*extra'
    if ((Get-FileHash -LiteralPath $archivePath).Hash -cne $archiveHash) { throw 'Mutation fixture changed the pinned archive.' }
    if ($TerminalSourceRoot) {
        Assert-TerminalPackages -PackagesRoot (Join-Path $TerminalSourceRoot 'packages') -LockPath "$repo/tools/native-terminal-app/build-dependencies.lock.json" -IncludeWpf
        $script:passed++
    }
    Write-Host "PASS: $script:passed native package payload checks."
    $success=$true
} finally {
    $allowed=[IO.Path]::GetFullPath((Join-Path $repo 'artifacts'))+[IO.Path]::DirectorySeparatorChar
    if (-not ([IO.Path]::GetFullPath($tempRoot)).StartsWith($allowed,[StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe package fixture cleanup.' }
    if ($success) { Remove-Item -LiteralPath $tempRoot -Recurse -Force }
    else { Write-Host "Failure evidence retained: $tempRoot" }
}
