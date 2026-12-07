$ErrorActionPreference = 'Stop'
if (-not ('TheConnectorApp.NativeShell.Companion.ConnectorManifestBuild' -as [type])) {
    $definitions = [Text.StringBuilder]::new()
    [void]$definitions.AppendLine('#nullable enable')
    [void]$definitions.AppendLine('global using System; global using System.IO; global using System.Linq; global using System.Collections.Generic; global using System.Threading; global using System.Threading.Tasks;')
    foreach ($name in @('TerminalCompanionTrust','TerminalRuntimeInventory','TerminalTrustValidation','TerminalFileGuards','TerminalManifestAnchor','ShellAuthenticode','TerminalCompanionLauncher','TerminalDisplayIdentity','ShellCompanionProcess','ShellPipe','ShellProtocol','ShellWire')) {
        $source = Get-Content -LiteralPath "$PSScriptRoot/../../TheConnectorApp/NativeShell/Companion/$name.cs" -Raw
        # Put the file's own usings inside its namespace; preserve its actual body.
        $source = $source.Replace('namespace TheConnectorApp.NativeShell.Companion;', '')
        [void]$definitions.AppendLine('namespace TheConnectorApp.NativeShell.Companion {')
        [void]$definitions.AppendLine($source)
        [void]$definitions.AppendLine('}')
    }
    [void]$definitions.AppendLine((Get-Content -LiteralPath "$PSScriptRoot/AuthenticatedManifestBuilder.cs" -Raw))
    Add-Type -TypeDefinition $definitions.ToString()
}
