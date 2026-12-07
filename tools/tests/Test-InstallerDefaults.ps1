$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Load production function definitions only; never invoke the installer itself.
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../Launcher/Installer.ps1')), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'Installer parse failed.' }
foreach ($definition in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
    Invoke-Expression $definition.Extent.Text
}
function Write-Log([string]$message) { [void]$script:messages.Add($message) }
function Assert-That([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }
function Put-Text([string]$path, [string]$text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
}
function Put-Json([string]$path, $value) { Put-Text $path ($value | ConvertTo-Json -Depth 30) }
function Get-Json([string]$path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
function Hash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Command([string]$id, [string]$name = 'Command', [string]$text = 'echo saved') { [pscustomobject]@{id=$id;name=$name;text=$text} }
function Library($commands = @(), $groups = @()) {
    [pscustomobject]@{schemaVersion=1;revision=0;visible=$true;width=300;groups=@($groups);ungrouped=@($commands)}
}
function SavedGroup([string]$id, $commands = @()) { [pscustomobject]@{id=$id;name='Folder';expanded=$true;commands=@($commands)} }
function Fz([string]$bookmarks = '', [string]$settings = '<Setting name="Timeout">20</Setting>') {
    '<FZConnector6 version="6.6.0" platform="windows"><Settings>' + $settings + '<Setting name="Remote bookmarks"><Bookmarks>' + $bookmarks + '</Bookmarks></Setting></Settings></FZConnector6>'
}
function Read-Fz { $d=New-Object Xml.XmlDocument; $d.Load($fzConnectorConfigPath); return ,$d }

$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('ConnectorDefaultsTests-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixtureRoot)
$passed = 0; $failed = 0
function Case([string]$name, [scriptblock]$body) {
    $caseRoot=Join-Path $fixtureRoot ([guid]::NewGuid().ToString('N'))
    $script:defaultsRoot=Join-Path $caseRoot 'Defaults'
    $script:defaultsAppRoot=Join-Path $defaultsRoot 'app'
    $script:defaultsFzcRoot=Join-Path $defaultsRoot 'fzc'
    $script:settingsRoot=Join-Path $caseRoot 'LocalAppData/TheConnector'
    $script:fzConnectorSettingsRoot=Join-Path $settingsRoot 'fzconnector'
    $script:fzConnectorConfigPath=Join-Path $fzConnectorSettingsRoot 'fzconnector.xml'
    $script:shellSource=Join-Path $defaultsRoot 'terminal/saved-commands.json'
    $script:shellTarget=Join-Path $settingsRoot 'Terminal/saved-commands.json'
    $script:ledgerPath=Join-Path $settingsRoot 'defaults-state.json'
    $script:fzSource=Join-Path $defaultsFzcRoot 'fzconnector.xml'
    $script:installedExe=Join-Path $settingsRoot 'App/TheConnector.exe'
    $script:legacyCleanupThreshold=[version]'7.0.0'
    $script:messages=New-Object 'Collections.Generic.List[string]'
    [void][IO.Directory]::CreateDirectory($defaultsAppRoot)
    try { & $body; $script:passed++; Write-Host "PASS $name" }
    catch { $script:failed++; Write-Host "FAIL $name : $_"; $script:messages | ForEach-Object { Write-Host "  $_" } }
}
try {
    Case 'new install seeds shell, FileZilla and app defaults' {
        Put-Json $shellSource (Library @((Command 'default-one')))
        Put-Text $fzSource (Fz '<B name="One" path="/one"/>')
        Put-Json (Join-Path $defaultsAppRoot 'paths.json') @{CsvPath='default'}
        Apply-DefaultFiles
        Assert-That (Test-Path $shellTarget) 'Shell defaults were not seeded.'
        Assert-That ((Get-Json $shellTarget).ungrouped.Count -eq 1) 'Missing shell default.'
        Assert-That ((Read-Fz).SelectNodes('//B').Count -eq 1) 'Missing FileZilla default.'
        Assert-That (Test-Path $ledgerPath) 'Applied defaults were not recorded.'
    }
    Case 'existing app JSON is untouched' {
        $target=Join-Path $settingsRoot 'paths.json'
        Put-Json (Join-Path $defaultsAppRoot 'paths.json') @{CsvPath='default'}
        Put-Text $target '{"CsvPath":"custom","Other":true}'
        $before=Hash $target; Apply-DefaultFiles
        Assert-That ((Hash $target) -eq $before) 'Existing app JSON was overwritten.'
    }
    Case 'shell appends while preserving user content and presentation' {
        Put-Json $shellSource (Library @((Command 'default-one')) @((SavedGroup 'folder' @((Command 'nested')))))
        $user=Library @((Command 'custom' 'My command' 'pwd')); $user.width=478; $user.visible=$false; $user.revision=19
        Put-Json $shellTarget $user; Apply-DefaultFiles; $actual=Get-Json $shellTarget
        Assert-That ($actual.width -eq 478 -and -not $actual.visible -and $actual.revision -eq 20) 'User presentation or revision lost.'
        Assert-That ($actual.ungrouped[0].id -eq 'custom' -and $actual.ungrouped[1].id -eq 'default-one') 'User order lost.'
        Assert-That ($actual.groups[0].commands[0].id -eq 'nested') 'Folder default missing.'
    }
    Case 'shell edits moves deletions and deleted folders survive future defaults' {
        Put-Json $shellSource (Library @((Command 'one'),(Command 'two')) @((SavedGroup 'folder' @((Command 'nested')))))
        Apply-DefaultFiles; $user=Get-Json $shellTarget
        $user.ungrouped=@(); $user.groups=@((SavedGroup 'custom-folder' @((Command 'one' 'Renamed' 'echo changed')))); $user.revision++
        Put-Json $shellTarget $user
        Put-Json $shellSource (Library @((Command 'one'),(Command 'two'),(Command 'three')) @((SavedGroup 'folder' @((Command 'nested'),(Command 'later-nested')))))
        Apply-DefaultFiles; $actual=Get-Json $shellTarget
        Assert-That ($actual.groups.Count -eq 1 -and $actual.groups[0].id -eq 'custom-folder') 'Deleted folder was restored.'
        Assert-That ($actual.groups[0].commands[0].text -eq 'echo changed') 'Moved user edit overwritten.'
        Assert-That ($actual.ungrouped.Count -eq 2 -and $actual.ungrouped[0].id -eq 'three' -and $actual.ungrouped[1].id -eq 'later-nested') 'Deleted defaults returned or new default missing.'
    }
    Case 'repeat update preserves file bytes' {
        Put-Json $shellSource (Library @((Command 'one'))); Put-Text $fzSource (Fz '<B name="One" path="/one"/>')
        Apply-DefaultFiles; $a=Hash $shellTarget; $b=Hash $fzConnectorConfigPath; $c=Hash $ledgerPath
        Apply-DefaultFiles
        Assert-That ((Hash $shellTarget) -eq $a -and (Hash $fzConnectorConfigPath) -eq $b -and (Hash $ledgerPath) -eq $c) 'No-op rewrote a file.'
    }
    Case 'existing FileZilla first adoption preserves bytes then merges new paths' {
        Put-Text $fzSource (Fz '<B name="One" path="/one"/><B name="Deleted" path="/deleted"/>')
        Put-Text $fzConnectorConfigPath (Fz '<B name="Renamed" path="/edited"/><B name="Custom" path="/custom"/>' '<Setting name="Timeout">99</Setting><Setting name="Tab data" sensitive="1"><Tab custom="yes"/></Setting>')
        $before=Hash $fzConnectorConfigPath; Apply-DefaultFiles
        Assert-That ((Hash $fzConnectorConfigPath) -eq $before) 'First adoption replaced or resurrected old bookmarks.'
        Put-Text $fzSource (Fz '<B name="One" path="/one"/><B name="Deleted" path="/deleted"/><B name="Future" path="/future"/>')
        Apply-DefaultFiles; $actual=Read-Fz
        Assert-That ($actual.SelectNodes('//B').Count -eq 3) 'Future bookmark not appended exactly once.'
        Assert-That ($actual.SelectSingleNode('//Setting[@name="Timeout"]').InnerText -eq '99') 'User setting overwritten.'
        Assert-That ($actual.SelectSingleNode('//Tab').GetAttribute('custom') -eq 'yes') 'Session data overwritten.'
    }
    Case 'FileZilla default edits and deletions survive subsequent additions' {
        Put-Text $fzSource (Fz '<B name="One" path="/one"/><B name="Two" path="/two"/>'); Apply-DefaultFiles
        Put-Text $fzConnectorConfigPath (Fz '<B name="Renamed" path="/changed"/>')
        Put-Text $fzSource (Fz '<B name="One" path="/one"/><B name="Two" path="/two"/><B name="Three" path="/three"/>')
        Apply-DefaultFiles; $actual=Read-Fz
        Assert-That ($actual.SelectNodes('//B').Count -eq 2 -and $actual.SelectNodes('//B[@path="/three"]').Count -eq 1) 'Edited/deleted defaults returned.'
    }
    Case 'bookmark limit defers new defaults until space is available' {
        Put-Text $fzSource (Fz '<B name="Old" path="/old"/>')
        $bookmarks=''; 1..100 | ForEach-Object { $bookmarks += '<B name="N{0}" path="/{0}"/>' -f $_ }
        Put-Text $fzConnectorConfigPath (Fz $bookmarks); Apply-DefaultFiles
        Put-Text $fzSource (Fz '<B name="Old" path="/old"/><B name="Future" path="/future"/>'); Apply-DefaultFiles
        Assert-That ((Read-Fz).SelectNodes('//B').Count -eq 100) 'Bookmark cap exceeded.'
        $d=Read-Fz; $node=$d.SelectSingleNode('//B'); [void]$node.ParentNode.RemoveChild($node); $d.Save($fzConnectorConfigPath)
        Apply-DefaultFiles
        Assert-That ((Read-Fz).SelectNodes('//B[@path="/future"]').Count -eq 1) 'Deferred bookmark never retried.'
    }
    Case 'malformed shell target remains unchanged' {
        Put-Json $shellSource (Library @((Command 'one'))); Put-Text $shellTarget '{broken'; $before=Hash $shellTarget
        Apply-DefaultFiles; Assert-That ((Hash $shellTarget) -eq $before) 'Malformed user library overwritten.'
    }
    Case 'unsafe shell source is rejected without mutation' {
        Put-Json $shellSource (Library @((Command 'one' 'Unsafe' "echo bad`n"))); Put-Json $shellTarget (Library @((Command 'custom')))
        $before=Hash $shellTarget; Apply-DefaultFiles; Assert-That ((Hash $shellTarget) -eq $before) 'Unsafe source applied.'
    }
    Case 'malformed FileZilla source and target remain unchanged' {
        Put-Text $fzSource '<broken'; Put-Text $fzConnectorConfigPath (Fz '<B name="Custom" path="/custom"/>'); $before=Hash $fzConnectorConfigPath
        Apply-DefaultFiles; Assert-That ((Hash $fzConnectorConfigPath) -eq $before) 'Bad source changed user XML.'
        Put-Text $fzSource (Fz '<B name="Default" path="/default"/>'); Put-Text $fzConnectorConfigPath '<broken'; $before=Hash $fzConnectorConfigPath
        Apply-DefaultFiles; Assert-That ((Hash $fzConnectorConfigPath) -eq $before) 'Bad user XML overwritten.'
    }
    Case 'malformed ledger prevents changes' {
        Put-Json $shellSource (Library @((Command 'one'))); Put-Json $shellTarget (Library @((Command 'custom')))
        Put-Text $ledgerPath '{"schemaVersion":9}'; $before=Hash $shellTarget; $state=Hash $ledgerPath
        Apply-DefaultFiles
        Assert-That ((Hash $shellTarget) -eq $before -and (Hash $ledgerPath) -eq $state) 'Invalid ledger was ignored or overwritten.'
    }
    Case 'target-written ledger-missing retry does not duplicate shell items' {
        Put-Json $shellSource (Library @((Command 'one')) @((SavedGroup 'group' @((Command 'nested')))))
        Put-Json $shellTarget (Library @((Command 'one')) @((SavedGroup 'group' @((Command 'nested')))))
        $before=Hash $shellTarget; Apply-DefaultFiles
        Assert-That ((Hash $shellTarget) -eq $before) 'Retry duplicated existing items or rewrote library.'
    }
    Case 'unknown fields and duplicate JSON keys are not repaired by overwriting' {
        Put-Json $shellSource (Library @((Command 'one')))
        foreach ($content in @(
            '{"schemaVersion":1,"revision":0,"visible":true,"width":300,"groups":[],"ungrouped":[],"extra":1}',
            '{"schemaVersion":1,"revision":0,"visible":true,"width":300,"width":400,"groups":[],"ungrouped":[]}',
            '{"schemaVersion":1,"revision":0,"visible":true,"width":300,"groups":[],"ungrouped":[{"id":"x","id":"y","name":"N","text":"pwd"}]}')) {
            Put-Text $shellTarget $content; $before=Hash $shellTarget; Apply-DefaultFiles
            Assert-That ((Hash $shellTarget) -eq $before) 'Unsupported JSON was rewritten.'
        }
    }
    Case 'UTF8 text and uint64 revisions are preserved exactly' {
        $unicode='caf' + [char]0xE9 + ' ' + [char]0x65E5 + [char]0x672C
        Put-Json $shellSource (Library @((Command 'new' $unicode ('echo ' + $unicode))))
        Put-Text $shellTarget '{"schemaVersion":1,"revision":18446744073709551614,"visible":true,"width":300,"groups":[],"ungrouped":[]}'
        Apply-DefaultFiles
        $actual=Read-DefaultsJson $shellTarget
        Assert-That ($actual.revision -eq [uint64]::MaxValue -and $actual.ungrouped[0].name -ceq $unicode) 'Revision or Unicode text changed.'
        $before=Hash $shellTarget; Apply-DefaultFiles
        Assert-That ((Hash $shellTarget) -eq $before) 'No-op maximum revision was rewritten.'
        Put-Json $shellSource (Library @((Command 'new'),(Command 'later'))); Apply-DefaultFiles
        Assert-That ((Hash $shellTarget) -eq $before) 'Exhausted revision was overwritten.'
    }
    Case 'missing FileZilla target does not resurrect defaults recorded earlier' {
        Put-Text $fzSource (Fz '<B name="One" path="/one"/>'); Apply-DefaultFiles
        [IO.File]::Delete($fzConnectorConfigPath)
        Put-Text $fzSource (Fz '<B name="One" path="/one"/><B name="Future" path="/future"/>'); Apply-DefaultFiles
        $actual=Read-Fz
        Assert-That ($actual.SelectNodes('//B').Count -eq 1 -and $actual.SelectNodes('//B[@path="/future"]').Count -eq 1) 'Deleted FileZilla data was resurrected.'
    }
    Case 'fresh FileZilla defaults obey bookmark cap and reject duplicate paths' {
        $bookmarks=''; 1..101 | ForEach-Object { $bookmarks += '<B name="N{0}" path="/{0}"/>' -f $_ }
        Put-Text $fzSource (Fz $bookmarks); Apply-DefaultFiles
        Assert-That ((Read-Fz).SelectNodes('//B').Count -eq 100) 'Fresh profile bypassed bookmark cap.'
        $before=Hash $fzConnectorConfigPath
        Put-Text $fzSource (Fz '<B name="First" path="/duplicate"/><B name="Second" path="/duplicate"/>'); Apply-DefaultFiles
        Assert-That ((Hash $fzConnectorConfigPath) -eq $before) 'Duplicate source paths were accepted.'
    }
    Case 'failed atomic target replacement leaves target and ledger unchanged then retries' {
        Put-Json $shellSource (Library @((Command 'one'))); Apply-DefaultFiles
        Put-Json $shellSource (Library @((Command 'one'),(Command 'future')))
        $before=Hash $shellTarget; $state=Hash $ledgerPath
        $lock=[IO.File]::Open($shellTarget,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try { Apply-DefaultFiles } finally { $lock.Dispose() }
        Assert-That ((Hash $shellTarget) -eq $before -and (Hash $ledgerPath) -eq $state) 'Failed target replacement changed content or retired unapplied defaults.'
        Apply-DefaultFiles; Assert-That ((Get-Json $shellTarget).ungrouped.Count -eq 2) 'Target failure prevented later retry.'
    }
    Case 'failed ledger replacement restores original bytes before retrying' {
        Put-Json $shellSource (Library @((Command 'one'))); Put-Text $fzSource (Fz '<B name="One" path="/one"/>'); Apply-DefaultFiles
        Put-Json $shellSource (Library @((Command 'one'),(Command 'future')))
        Put-Text $fzSource (Fz '<B name="One" path="/one"/><B name="Future" path="/future"/>')
        $before=Hash $ledgerPath; $a=Hash $shellTarget; $b=Hash $fzConnectorConfigPath
        $lock=[IO.File]::Open($ledgerPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try { Apply-DefaultFiles } finally { $lock.Dispose() }
        Assert-That ((Hash $ledgerPath) -eq $before) 'Locked ledger was replaced.'
        Assert-That ((Hash $shellTarget) -eq $a -and (Hash $fzConnectorConfigPath) -eq $b) 'Targets retained unrecorded default additions.'
        Apply-DefaultFiles
        Assert-That ((Get-Json $shellTarget).ungrouped.Count -eq 2 -and (Read-Fz).SelectNodes('//B').Count -eq 2 -and (Hash $ledgerPath) -ne $before) 'Retry duplicated or failed to record target contents.'
    }
    Case 'failed first ledger write removes newly seeded libraries' {
        Put-Json $shellSource (Library @((Command 'one'))); Put-Text $fzSource (Fz '<B name="One" path="/one"/>')
        [void][IO.Directory]::CreateDirectory($ledgerPath)
        Apply-DefaultFiles
        Assert-That (-not (Test-Path $shellTarget) -and -not (Test-Path $fzConnectorConfigPath)) 'New libraries remained without their applied-defaults ledger.'
    }
    Case 'new FileZilla settings are seeded once and user deletions stay deleted' {
        Put-Text $fzSource (Fz); Put-Text $fzConnectorConfigPath (Fz); Apply-DefaultFiles
        Put-Text $fzSource (Fz '' '<Setting name="Timeout">20</Setting><Setting name="Future setting">default</Setting>'); Apply-DefaultFiles
        $d=Read-Fz; $node=$d.SelectSingleNode('//Setting[@name="Future setting"]')
        Assert-That ($null -ne $node) 'New setting not seeded.'
        [void]$node.ParentNode.RemoveChild($node); $d.Save($fzConnectorConfigPath); $before=Hash $fzConnectorConfigPath
        Apply-DefaultFiles; Assert-That ((Hash $fzConnectorConfigPath) -eq $before) 'Deleted setting was restored.'
    }
    Case 'missing app executable is a repair install preserving settings' {
        Put-Json $shellTarget (Library @((Command 'custom')))
        Assert-That (-not (Test-LegacyCleanupRequired $null)) 'Missing executable would wipe existing settings.'
    }
    Case 'genuine legacy cleanup preserves terminal FileZilla and defaults state' {
        $script:legacySettingsRoot=Join-Path $settingsRoot 'UnusedRoamingFixture'
        $script:lockFilePath=Join-Path $settingsRoot 'installer.lock'
        $script:installerVersion='7.1.10'
        Put-Json $shellTarget (Library @((Command 'custom')))
        Put-Text $fzConnectorConfigPath (Fz '<B name="Custom" path="/custom"/>')
        Put-Text $ledgerPath '{"fixture":true}'; Put-Text (Join-Path $settingsRoot 'obsolete.txt') 'old'
        $a=Hash $shellTarget; $b=Hash $fzConnectorConfigPath; $c=Hash $ledgerPath
        Clear-LegacyConnectorState
        Assert-That ((Hash $shellTarget) -eq $a -and (Hash $fzConnectorConfigPath) -eq $b -and (Hash $ledgerPath) -eq $c) 'Legacy cleanup deleted customization.'
        Assert-That (-not (Test-Path (Join-Path $settingsRoot 'obsolete.txt'))) 'Legacy cleanup was disabled entirely.'
    }
} finally {
    $resolved=[IO.Path]::GetFullPath($fixtureRoot)
    $expected=[IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (-not $resolved.StartsWith($expected, [StringComparison]::OrdinalIgnoreCase) -or (Split-Path $resolved -Leaf) -notlike 'ConnectorDefaultsTests-*') { throw 'Unsafe fixture cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
Write-Host "Installer defaults: $passed passed, $failed failed."
if ($failed) { exit 1 }
