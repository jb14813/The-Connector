[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$Executable = (Get-Item -LiteralPath $Executable).FullName
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'tools/native-terminal-app/build-release.ps1'),[ref]$null,[ref]$null)
$definition = $ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-NativeRuntimeIdentity'},$true)
if (-not $definition) { throw 'Production native identity verifier missing.' }
. ([scriptblock]::Create($definition.Extent.Text))
$lock = Get-Content (Join-Path $root 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
$expectedRevision = $lock.connectorVersion
Assert-NativeRuntimeIdentity $Executable
Write-Host 'PASS actual Connector native executable identity.'
$lock.connectorVersion = '7.9.0.999'
$rejected = $false
try { Assert-NativeRuntimeIdentity $Executable } catch { $rejected = $true }
if (-not $rejected) { throw 'Actual executable accepted under wrong locked revision.' }
$lock.connectorVersion = $expectedRevision
$rejected = $false
try { Assert-NativeRuntimeIdentity (Join-Path $env:WINDIR 'System32/kernel32.dll') } catch { $rejected = $true }
if (-not $rejected) { throw 'Unrelated native image accepted as companion.' }
Write-Host 'PASS wrong revision and unrelated native image rejected by actual verifier.'
