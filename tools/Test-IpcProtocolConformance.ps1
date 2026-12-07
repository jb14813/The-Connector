[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $FzConnectorRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$connectorRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fzRoot = [IO.Path]::GetFullPath($FzConnectorRoot)

$connectorProtocolPath = Join-Path $connectorRoot 'TheConnectorApp\Modules\Ipc\IpcProtocol.cs'
$connectorPipePath = Join-Path $connectorRoot 'TheConnectorApp\Modules\Ipc\IpcPipeHost.cs'
$fzProtocolHeaderPath = Join-Path $fzRoot 'src\engine\connector\protocol.h'
$fzSocketPath = Join-Path $fzRoot 'src\engine\connector\connector_socket.cpp'
$fzPipePath = Join-Path $fzRoot 'src\engine\connector\pipe_client.cpp'
$fzLimitsPath = Join-Path $fzRoot 'src\engine\connector\pipe_message_limits.h'
$protocolDocumentPath = Join-Path $fzRoot 'PROTOCOL.md'

foreach ($path in @(
    $connectorProtocolPath,
    $connectorPipePath,
    $fzProtocolHeaderPath,
    $fzSocketPath,
    $fzPipePath,
    $fzLimitsPath,
    $protocolDocumentPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Required protocol source is missing: $path"
    }
}

function Get-Block {
    param(
        [Parameter(Mandatory)][string] $Text,
        [Parameter(Mandatory)][string] $Start,
        [Parameter(Mandatory)][string] $End
    )

    $startIndex = $Text.IndexOf($Start, [StringComparison]::Ordinal)
    if ($startIndex -lt 0) { throw "Could not find block start '$Start'." }
    $endIndex = $Text.IndexOf($End, $startIndex + $Start.Length, [StringComparison]::Ordinal)
    if ($endIndex -lt 0) { throw "Could not find block end '$End'." }
    return $Text.Substring($startIndex, $endIndex - $startIndex)
}

function Get-QuotedValues {
    param(
        [Parameter(Mandatory)][string] $Text,
        [Parameter(Mandatory)][string] $Pattern
    )

    return @(
        [regex]::Matches($Text, $Pattern) |
            ForEach-Object { $_.Groups[1].Value } |
            Sort-Object -Unique
    )
}

function Assert-ExactSet {
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string[]] $Actual,
        [Parameter(Mandatory)][string[]] $Expected
    )

    $actualSorted = @($Actual | Sort-Object -Unique)
    $expectedSorted = @($Expected | Sort-Object -Unique)
    $difference = @(Compare-Object -ReferenceObject $expectedSorted -DifferenceObject $actualSorted)
    if ($difference.Count -ne 0) {
        $detail = $difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }
        throw "$Name drifted:`n$($detail -join [Environment]::NewLine)"
    }
}

function Assert-ContainsLiteral {
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $Text,
        [Parameter(Mandatory)][string] $Literal
    )

    if (-not $Text.Contains($Literal, [StringComparison]::Ordinal)) {
        throw "$Name is missing required literal: $Literal"
    }
}

$activeFzToConnector = @(
    'hello', 'session_ack', 'list', 'download', 'upload', 'delete',
    'rmdir', 'mkdir', 'rename', 'chmod', 'file_exists_reply', 'cancel'
)
$activeConnectorToFz = @(
    'welcome', 'open_session', 'list_result', 'result',
    'transfer_progress', 'transfer_done', 'file_exists', 'log',
    'remote_state_changed'
)
$legacyConnectorInputs = @('queue_pause', 'queue_resume')
$legacyFzInputs = @('session_state')
$fileExistsActions = @(
    'skip', 'overwrite', 'overwrite_newer', 'overwrite_size',
    'overwrite_size_or_newer', 'resume', 'rename'
)

$connectorProtocol = Get-Content -LiteralPath $connectorProtocolPath -Raw
$connectorPipe = Get-Content -LiteralPath $connectorPipePath -Raw
$fzProtocolHeader = Get-Content -LiteralPath $fzProtocolHeaderPath -Raw
$fzSocket = Get-Content -LiteralPath $fzSocketPath -Raw
$fzPipe = Get-Content -LiteralPath $fzPipePath -Raw
$fzLimits = Get-Content -LiteralPath $fzLimitsPath -Raw
$protocolDocument = Get-Content -LiteralPath $protocolDocumentPath -Raw

$ipcMessageBlock = Get-Block $connectorProtocol 'internal static class IpcMsg' 'internal static class IpcFileExistsAction'
$connectorMessages = Get-QuotedValues $ipcMessageBlock 'public\s+const\s+string\s+\w+\s*=\s*"([^"]+)"\s*;'
$fzMessages = Get-QuotedValues $fzProtocolHeader 'constexpr\s+const\s+char\*\s+MSG_\w+\s*=\s*"([^"]+)"\s*;'

Assert-ExactSet 'The Connector IpcMsg set' $connectorMessages @(
    $activeFzToConnector + $activeConnectorToFz + $legacyConnectorInputs
)
Assert-ExactSet 'FZConnector protocol constant set' $fzMessages @(
    $activeFzToConnector + $activeConnectorToFz + $legacyFzInputs
)

$actionBlock = Get-Block $connectorProtocol 'internal static class IpcFileExistsAction' 'internal static class IpcLogLevel'
$connectorActions = Get-QuotedValues $actionBlock 'public\s+const\s+string\s+\w+\s*=\s*"([^"]+)"\s*;'
$fzActions = Get-QuotedValues $fzSocket 'action\s*=\s*"([^"]+)"'
Assert-ExactSet 'file_exists action set in The Connector' $connectorActions $fileExistsActions
Assert-ExactSet 'file_exists action set in FZConnector' $fzActions $fileExistsActions

$documentHeadings = @(
    $protocolDocument -split "`r?`n" |
        Where-Object { $_.StartsWith('### ', [StringComparison]::Ordinal) }
)
foreach ($message in @($activeFzToConnector + $activeConnectorToFz + $legacyFzInputs)) {
    if (-not ($documentHeadings | Where-Object { $_.Contains("``$message``", [StringComparison]::Ordinal) })) {
        throw "PROTOCOL.md has no message heading for '$message'."
    }
}
foreach ($legacy in $legacyConnectorInputs) {
    Assert-ContainsLiteral 'PROTOCOL.md legacy-input policy' $protocolDocument "``$legacy``"
}
foreach ($deadMessage in @('close_session', 'set_local_dir')) {
    if ($protocolDocument.Contains("``$deadMessage``", [StringComparison]::Ordinal) -or
        $fzMessages -contains $deadMessage -or
        $connectorMessages -contains $deadMessage) {
        throw "Dead message '$deadMessage' was reintroduced."
    }
}

if ($protocolDocument.Contains('newline-delimited', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'PROTOCOL.md still claims newline-delimited framing.'
}
Assert-ContainsLiteral 'PROTOCOL.md framing' $protocolDocument 'Windows named-pipe **message**'
Assert-ContainsLiteral 'PROTOCOL.md framing' $protocolDocument 'one pipe write for one logical frame'
Assert-ContainsLiteral 'PROTOCOL.md frame cap' $protocolDocument '64 MiB'
Assert-ContainsLiteral 'The Connector shared frame cap' $connectorProtocol 'public const int MaxFrameBytes = 64 * 1024 * 1024;'
Assert-ContainsLiteral 'The Connector outbound frame guard' $connectorPipe 'if (bytes.Length > _maxFrameBytes)'
Assert-ContainsLiteral 'The Connector inbound logical frame guard' $connectorPipe 'int remaining = _maxFrameBytes - pos;'
Assert-ContainsLiteral 'FZConnector shared frame cap' $fzLimits 'kConnectorPipeMaxMessageBytes = 64 * 1024 * 1024;'
Assert-ContainsLiteral 'FZConnector outbound frame guard' $fzPipe 'if (!IsConnectorPipeMessageSizeAllowed(data.size()))'
Assert-ContainsLiteral 'FZConnector inbound frame guard' $fzPipe 'ConnectorPipeMessageAccumulator message(kConnectorPipeMaxMessageBytes);'
Assert-ContainsLiteral 'PROTOCOL.md version' $protocolDocument '**Protocol version:** 1'
Assert-ContainsLiteral 'FZConnector hello version' $fzPipe 'hello["version"] = 1;'
Assert-ContainsLiteral 'The Connector welcome version' $connectorPipe 'new WelcomeFrame(1)'

foreach ($action in $fileExistsActions) {
    Assert-ContainsLiteral 'PROTOCOL.md file_exists actions' $protocolDocument "``$action``"
}

Write-Host "IPC protocol conformance passed. Connector='$connectorRoot'; FZConnector='$fzRoot'."
