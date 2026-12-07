$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$source = Join-Path $PSScriptRoot '../../Launcher/Installer.ps1'
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    [IO.Path]::GetFullPath($source), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'Installer parse failed.' }
$definition = $ast.Find({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
    $node.Name -eq 'Restore-InstalledExecutable'
}, $true)
if ($null -eq $definition) { throw 'ASSERT: Installer must restore the payload executable locally.' }
. ([scriptblock]::Create($definition.Extent.Text))

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('ConnectorPayload-' + [guid]::NewGuid().ToString('N'))
try {
    $sourceRoot = Join-Path $fixture 'distribution/TheConnector'
    $installRoot = Join-Path $fixture 'LocalAppData/TheConnector/App'
    $installedExe = Join-Path $installRoot 'TheConnector.exe'
    [void][IO.Directory]::CreateDirectory($sourceRoot)
    [void][IO.Directory]::CreateDirectory($installRoot)
    $sourcePayload = Join-Path $sourceRoot 'TheConnector.payload'
    $installedPayload = Join-Path $installRoot 'TheConnector.payload'
    [IO.File]::WriteAllBytes($sourcePayload, [byte[]](1,2,3,4))
    Copy-Item -LiteralPath $sourcePayload -Destination $installedPayload
    Restore-InstalledExecutable
    if (-not [IO.File]::Exists($installedExe) -or [IO.File]::Exists($installedPayload)) {
        throw 'ASSERT: Payload was not restored to the installed executable.'
    }
    if ((Get-FileHash -LiteralPath $installedExe).Hash -ne (Get-FileHash -LiteralPath $sourcePayload).Hash) {
        throw 'ASSERT: Payload bytes changed during restoration.'
    }
    if ([IO.File]::Exists((Join-Path $sourceRoot 'TheConnector.exe'))) {
        throw 'ASSERT: Installer made the source distribution executable.'
    }
    'PASS: Restores the executable locally without changing the source payload or its bytes.'

    $rejected = $false
    try { Restore-InstalledExecutable } catch { $rejected = $true }
    if (-not $rejected) { throw 'ASSERT: Missing copied payload must fail before launch.' }
    'PASS: Missing payload fails before launch.'

    Copy-Item -LiteralPath $sourcePayload -Destination $installedPayload
    $lock = [IO.File]::Open($installedExe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $rejected = $false
        try { Restore-InstalledExecutable } catch { $rejected = $true }
        if (-not $rejected) { throw 'ASSERT: Locked executable must fail before launch.' }
    }
    finally { $lock.Dispose() }
    'PASS: Locked destination fails before launch.'
}
finally {
    if ([IO.Directory]::Exists($fixture)) { [IO.Directory]::Delete($fixture, $true) }
}
