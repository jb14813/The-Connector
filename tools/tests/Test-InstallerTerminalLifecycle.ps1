$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$installerSource = Join-Path $PSScriptRoot '../../Launcher/Installer.ps1'
$tokens = $null; $parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    [IO.Path]::GetFullPath($installerSource), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'Installer parse failed.' }
foreach ($name in @('Get-InstalledTerminalProcesses', 'Stop-AppForUpdate')) {
    $definition = $ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if ($definition.Count -eq 0 -and $name -ne 'Stop-AppForUpdate') { continue }
    if ($definition.Count -ne 1) { throw "Expected one $name definition." }
    # Evaluate definitions only. The installer top-level flow is never invoked.
    Invoke-Expression $definition[0].Extent.Text
}

$installRoot = 'C:\Fixture\TheConnector\App'
$installedExe = Join-Path $installRoot 'TheConnector.exe'
$settingsRoot = 'C:\Fixture\TheConnector'
$terminalExe = Join-Path $installRoot 'terminal\TheConnector.Terminal.exe'

function Assert-That([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }
function New-Record([string]$name, [string]$path, [int]$id = 100) {
    [pscustomobject]@{ Name=$name; RawPath=$path; Id=$id; KilledAt=$null; Delay=0;
        Survives=$false; KillFails=$false; IdentityFails=$false; HandleFails=$false;
        ExitOnPath=$false; Ended=$false; OnKill=$null; CommandLine=$path }
}
function Test-RecordExited($record) {
    return $record.Ended -or ($null -ne $record.KilledAt -and -not $record.Survives -and
        $script:fixture.Clock -ge ($record.KilledAt + $record.Delay))
}
function New-Snapshot($record) {
    $snapshot = [pscustomobject]@{ Record=$record; Id=$record.Id; Pinned=$false; PathRead=$false; Disposed=$false; DisposeCalls=0 }
    $snapshot | Add-Member ScriptProperty Handle {
        if ($this.Disposed) { throw 'Handle accessed after disposal.' }
        if ($this.Record.HandleFails) { throw 'Access denied opening process handle.' }
        $this.Pinned = $true
        [IntPtr]($this.Id + 1000)
    }
    $snapshot | Add-Member ScriptProperty Path {
        if ($this.Record.Name -eq 'TheConnector.Terminal' -and -not $this.Pinned) { throw 'Identity read before handle pin.' }
        if ($this.Record.ExitOnPath) { $this.Record.Ended=$true; throw 'Process exited during identity capture.' }
        if ($this.Record.IdentityFails) { throw 'Executable path unavailable.' }
        $this.PathRead=$true
        $this.Record.RawPath
    }
    $snapshot | Add-Member ScriptProperty HasExited {
        if ($this.Disposed) { throw 'Exit queried after handle disposal.' }
        Test-RecordExited $this.Record
    }
    $snapshot | Add-Member ScriptMethod Kill {
        if (-not $this.Pinned -or -not $this.PathRead -or $this.Disposed) { throw 'Kill without retained verified identity.' }
        [void]$script:fixture.NativeKills.Add($this)
        if ($this.Record.KillFails) { throw 'Termination denied.' }
        $this.Record.KilledAt=$script:fixture.Clock
        if ($null -ne $this.Record.OnKill) { & $this.Record.OnKill $this.Record }
    }
    $snapshot | Add-Member ScriptMethod Dispose { $this.Disposed=$true; $this.DisposeCalls++ }
    [void]$script:fixture.Snapshots.Add($snapshot)
    $snapshot
}

# Every external boundary called by the extracted functions is scoped here.
function Get-Process {
    [CmdletBinding()] param([string]$Name)
    if ($Name -notin @('TheConnector.Terminal','TheConnector','fzconnector','FleetTracker.Applet')) { throw "Unexpected process query: $Name" }
    if ($Name -eq 'TheConnector.Terminal') {
        $script:fixture.TerminalQueries++
        if ($script:fixture.InventoryError -and $script:fixture.TerminalQueries -ge $script:fixture.ErrorAfter) {
            Write-Error 'Inventory access denied.' -ErrorId 'ProcessInventoryDenied' -Category PermissionDenied
            return
        }
    }
    $found = @($script:fixture.Records | Where-Object { $_.Name -eq $Name -and -not (Test-RecordExited $_) })
    if ($found.Count -eq 0) {
        Write-Error "No process with name $Name" -ErrorId 'NoProcessFoundForGivenName' -Category ObjectNotFound
        return
    }
    foreach ($record in $found) { New-Snapshot $record }
}
function Get-CimInstance {
    [CmdletBinding()] param([string]$ClassName, [string]$Filter)
    if ($ClassName -ne 'Win32_Process' -or $Filter -ne "Name='msedgewebview2.exe'") { throw 'Unexpected CIM query.' }
    foreach ($record in $script:fixture.Records) {
        if ($record.Name -eq 'msedgewebview2' -and -not (Test-RecordExited $record)) {
            [pscustomobject]@{ ProcessId=$record.Id; CommandLine=$record.CommandLine }
        }
    }
}
function Stop-Process {
    [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject, [int]$Id, [switch]$Force)
    process {
        $record = $null
        if ($null -ne $InputObject) { $record=$InputObject.Record }
        else { $record=@($script:fixture.Records | Where-Object { $_.Id -eq $Id })[0] }
        if ($record.Name -eq 'TheConnector.Terminal') { throw 'Terminal must not be re-targeted by a stop cmdlet/PID.' }
        [void]$script:fixture.LegacyKills.Add($record.Name)
        $record.KilledAt=$script:fixture.Clock
    }
}
function Start-Sleep {
    param([int]$Seconds=0, [int]$Milliseconds=0)
    $script:fixture.Clock += $Seconds + $Milliseconds / 1000.0
    [void]$script:fixture.Sleeps.Add(($Seconds + $Milliseconds / 1000.0))
}
function Write-Log([string]$message) { [void]$script:fixture.Log.Add($message) }

$failures = New-Object 'System.Collections.Generic.List[string]'
$passed=0
function Invoke-Case([string]$name, [scriptblock]$setup, [scriptblock]$verify) {
    $script:fixture = [pscustomobject]@{ Records=@(); Clock=0.0; InventoryError=$false; ErrorAfter=1;
        TerminalQueries=0; Returned=$false; Failure=$null;
        NativeKills=(New-Object 'System.Collections.Generic.List[object]');
        LegacyKills=(New-Object 'System.Collections.Generic.List[string]');
        Snapshots=(New-Object 'System.Collections.Generic.List[object]');
        Sleeps=(New-Object 'System.Collections.Generic.List[double]');
        Log=(New-Object 'System.Collections.Generic.List[string]') }
    try {
        & $setup
        try { Stop-AppForUpdate; $script:fixture.Returned=$true } catch { $script:fixture.Failure=$_ }
        & $verify
        # A successful stop is the only point at which the caller may reach copy.
        if ($script:fixture.Returned) {
            $liveOwned=@($script:fixture.Records | Where-Object { $_.Name -eq 'TheConnector.Terminal' -and
                $_.RawPath -eq $terminalExe -and -not (Test-RecordExited $_) })
            Assert-That ($liveOwned.Count -eq 0) 'Returned to copy while installed terminal remained alive.'
        }
        $terminalSnapshots=@($script:fixture.Snapshots | Where-Object { $_.Record.Name -eq 'TheConnector.Terminal' })
        Assert-That (@($terminalSnapshots | Where-Object { -not $_.Disposed }).Count -eq 0) 'Terminal query handles were leaked.'
        Assert-That (@($terminalSnapshots | Where-Object { $_.DisposeCalls -ne 1 }).Count -eq 0) 'Terminal query lifetime was disposed more than once.'
        Write-Output "PASS $name"
        $script:passed++
    } catch { [void]$failures.Add("${name}: $_"); Write-Output "FAIL ${name}: $_" }
}

Invoke-Case 'exact terminal immediate exit' {
    $script:fixture.Records=@(New-Record 'TheConnector.Terminal' $terminalExe)
} {
    Assert-That $script:fixture.Returned 'Immediate exit should allow return.'
    Assert-That ($script:fixture.NativeKills.Count -eq 1) 'Exact native terminal was not killed once.'
    Assert-That ($script:fixture.Clock -eq 0) 'Immediate exit added delay.'
}
Invoke-Case 'normalized exact path' {
    $script:fixture.Records=@(New-Record 'TheConnector.Terminal' 'c:/fixture/THECONNECTOR/App/terminal/../terminal/TheConnector.Terminal.exe')
} { Assert-That ($script:fixture.Returned -and $script:fixture.NativeKills.Count -eq 1) 'Normalized exact path was not stopped.' }
Invoke-Case 'foreign same name and prefix sibling untouched' {
    $script:fixture.Records=@((New-Record 'TheConnector.Terminal' 'C:\Other\TheConnector.Terminal.exe' 101),
        (New-Record 'TheConnector.Terminal' "$installRoot-extra\terminal\TheConnector.Terminal.exe" 102))
} { Assert-That ($script:fixture.Returned -and $script:fixture.NativeKills.Count -eq 0) 'Foreign terminal was killed or blocked update.' }
Invoke-Case 'delayed exit uses existing wait' {
    $record=New-Record 'TheConnector.Terminal' $terminalExe; $record.Delay=3; $script:fixture.Records=@($record)
} { Assert-That ($script:fixture.Returned -and $script:fixture.Clock -eq 3) 'Delayed terminal was not awaited.' }
foreach ($killFails in @($false,$true)) {
    Invoke-Case "surviving terminal aborts (termination failure=$killFails)" {
        $record=New-Record 'TheConnector.Terminal' $terminalExe; $record.Survives=$true; $record.KillFails=$killFails
        $script:fixture.Records=@($record)
    } {
        Assert-That (-not $script:fixture.Returned -and $null -ne $script:fixture.Failure) 'Survivor allowed return to copy.'
        Assert-That ($script:fixture.Clock -eq 10) 'Survivor did not use established ten-second bound.'
    }
}
foreach ($failureKind in @('IdentityFails','HandleFails')) {
    Invoke-Case "unreadable $failureKind aborts without kill" {
        $record=New-Record 'TheConnector.Terminal' $terminalExe; $record.$failureKind=$true; $script:fixture.Records=@($record)
    } { Assert-That (-not $script:fixture.Returned -and $script:fixture.NativeKills.Count -eq 0) 'Unverified identity was killed or ignored.' }
}
Invoke-Case 'empty identity aborts' {
    $script:fixture.Records=@(New-Record 'TheConnector.Terminal' '')
} { Assert-That (-not $script:fixture.Returned -and $script:fixture.NativeKills.Count -eq 0) 'Empty identity was ignored.' }
Invoke-Case 'already exited identity race is safe' {
    $record=New-Record 'TheConnector.Terminal' $terminalExe; $record.ExitOnPath=$true; $script:fixture.Records=@($record)
} { Assert-That ($script:fixture.Returned -and $script:fixture.NativeKills.Count -eq 0) 'Exited candidate should not be killed.' }
Invoke-Case 'enumeration failure aborts' {
    $script:fixture.InventoryError=$true
} { Assert-That (-not $script:fixture.Returned) 'Failed enumeration was mistaken for absence.' }
Invoke-Case 'wait-loop enumeration failure aborts' {
    $record=New-Record 'TheConnector.Terminal' $terminalExe; $record.Delay=3; $script:fixture.Records=@($record)
    $script:fixture.InventoryError=$true; $script:fixture.ErrorAfter=2
} { Assert-That (-not $script:fixture.Returned) 'Failed wait-loop enumeration allowed copy.' }
Invoke-Case 'ordinary no-match permits update' {} { Assert-That $script:fixture.Returned 'Ordinary missing process was treated as inventory failure.' }
Invoke-Case 'PID reuse never targets replacement' {
    $record=New-Record 'TheConnector.Terminal' $terminalExe
    $record.OnKill={ param($old) $old.Ended=$true; $script:fixture.Records=@(New-Record 'TheConnector.Terminal' 'C:\Other\TheConnector.Terminal.exe' $old.Id) }
    $script:fixture.Records=@($record)
} {
    Assert-That ($script:fixture.Returned -and $script:fixture.NativeKills.Count -eq 1) 'PID-reuse scenario failed.'
    Assert-That ($script:fixture.NativeKills[0].Record.RawPath -eq $terminalExe) 'Killed replacement instead of captured identity.'
    Assert-That ($null -eq $script:fixture.Records[0].KilledAt) 'Foreign replacement was stopped.'
}
Invoke-Case 'existing main FZ Fleet WebView handling preserved' {
    $script:fixture.Records=@((New-Record 'TheConnector' $installedExe 201),
        (New-Record 'fzconnector' "$installRoot\fzconnector\fzconnector.exe" 202),
        (New-Record 'FleetTracker.Applet' "$installRoot\Fleet-Tracker\FleetTracker.Applet.exe" 203),
        (New-Record 'msedgewebview2' "$settingsRoot\WebView2" 204),
        (New-Record 'TheConnector' 'C:\Other\TheConnector.exe' 211),
        (New-Record 'fzconnector' 'C:\Other\fzconnector.exe' 212),
        (New-Record 'FleetTracker.Applet' 'C:\Other\FleetTracker.Applet.exe' 213),
        (New-Record 'msedgewebview2' 'C:\Other\WebView2' 214))
} {
    Assert-That $script:fixture.Returned 'Existing components did not stop.'
    Assert-That (($script:fixture.LegacyKills -join ',') -eq 'fzconnector,TheConnector,FleetTracker.Applet,msedgewebview2') 'Legacy stop targets/order changed.'
    Assert-That ($script:fixture.Clock -eq 0.5) 'Existing FZ grace changed.'
}

Write-Output "Installer AST lifecycle fixtures: $passed passed, $($failures.Count) failed; PowerShell $($PSVersionTable.PSVersion)."
if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
