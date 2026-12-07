[CmdletBinding()]
param([Parameter(Mandatory)][string]$EvidenceName)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$source = Join-Path $root 'artifacts/wt790'
$lock = Get-Content (Join-Path $root 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
foreach ($tool in @($lock.tools.msbuild,$lock.tools.compilerHostX86)) {
    if ((Get-FileHash -LiteralPath $tool.path).Hash -cne $tool.sha256) { throw 'Locked native model fixture tool differs' }
}
$evidence = Join-Path $root "artifacts/native-terminal-7.9.0/$EvidenceName"
if (Test-Path -LiteralPath $evidence) { throw 'Evidence directory already exists' }
New-Item -ItemType Directory -Path $evidence | Out-Null
$controlFixturePreviousArchitecture = [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE','Process')
try {
    [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITECTURE','x86','Process')
    foreach ($step in @(
        @{ Project='../terminal/parser/lib/parser.vcxproj'; Log='parser' },
        @{ Project='../types/lib/types.vcxproj'; Log='types' },
        @{ Project='TerminalControl/TerminalControlLib.vcxproj'; Log='control' },
        @{ Project='UnitTests_Control/Control.UnitTests.vcxproj'; Log='build' }
    )) {
        & $lock.tools.msbuild.path "$source/src/cascadia/$($step.Project)" /t:Build /p:Configuration=Release /p:Platform=x64 "/p:SolutionDir=$source\" /p:BuildProjectReferences=false "/p:VCToolsVersion=$($lock.vcToolsVersion)" "/p:WindowsTargetPlatformVersion=$($lock.windowsTargetPlatformVersion)" "/p:CLToolPath=$(Split-Path $lock.tools.compilerHostX86.path -Parent)" /p:CLToolExe=cl.exe /m:1 /nr:false "/bl:$evidence/$($step.Log).binlog" 2>&1 | Tee-Object "$evidence/$($step.Log).log"
        if ($LASTEXITCODE -ne 0) { throw "Native control fixture build failed: $($step.Project)" }
    }
} finally {
    [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITECTURE',$controlFixturePreviousArchitecture,'Process')
}
