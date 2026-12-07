[CmdletBinding()]
param([Parameter(Mandatory)][string]$EvidenceName)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$source = Join-Path $root 'artifacts/wt790'
$lock = Get-Content (Join-Path $root 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
foreach ($tool in @($lock.tools.msbuild,$lock.tools.compilerHostX86)) {
    if ((Get-FileHash -LiteralPath $tool.path).Hash -cne $tool.sha256) { throw 'Locked native fixture tool differs' }
}
$fixture = Join-Path $root 'artifacts/task5-adapter-fixture'
$evidence = Join-Path $root "artifacts/native-terminal-7.9.0/$EvidenceName"
if (Test-Path -LiteralPath $evidence) { throw 'Evidence directory already exists' }
New-Item -ItemType Directory -Path $evidence,"$fixture/connection","$fixture/core","$fixture/obj-connection","$fixture/obj-core" -Force | Out-Null
$common = @('/t:Build','/p:Configuration=Release','/p:Platform=x64',"/p:SolutionDir=$source\",'/p:BuildProjectReferences=false',
    "/p:VCToolsVersion=$($lock.vcToolsVersion)","/p:WindowsTargetPlatformVersion=$($lock.windowsTargetPlatformVersion)",
    "/p:CLToolPath=$(Split-Path $lock.tools.compilerHostX86.path -Parent)",'/p:CLToolExe=cl.exe','/m:1','/nr:false')
$adapterFixturePriorArchitecture = [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE','Process')
try {
    [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITECTURE','x86','Process')
    & $lock.tools.msbuild.path "$source/src/cascadia/TerminalConnection/TerminalConnection.vcxproj" @common "/bl:$evidence/strict.binlog" 2>&1 | Tee-Object "$evidence/strict.log"
    if ($LASTEXITCODE -ne 0) { throw 'Strict connection build failed' }
    $strict = "$source/bin/x64/Release/TerminalConnection/TerminalConnection.dll"
    $strictHash = (Get-FileHash -LiteralPath $strict).Hash
    # After the intended strict build, retain the normal output tree identity
    # across BOTH isolated builds, including GetPackagingOutputs dependencies.
    $normalOutput = "$source/bin/x64/Release"
    $normalBefore = @(Get-ChildItem -LiteralPath $normalOutput -Recurse -File | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{ path=[IO.Path]::GetRelativePath($normalOutput,$_.FullName); length=$_.Length; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    $normalBefore | ConvertTo-Json -Depth 4 | Set-Content "$evidence/normal-outputs-before.json"
    & $lock.tools.msbuild.path "$source/src/cascadia/TerminalConnection/TerminalConnection.vcxproj" @common "/p:OutDir=$fixture/connection/" "/p:IntDir=$fixture/obj-connection/" "/p:ForceImportBeforeCppTargets=$PSScriptRoot/TerminalNativePeer/FixtureConnection.targets" "/bl:$evidence/fixture.binlog" 2>&1 | Tee-Object "$evidence/fixture.log"
    if ($LASTEXITCODE -ne 0) { throw 'Recorded-trust fixture connection build failed' }
    if ((Get-FileHash -LiteralPath $strict).Hash -cne $strictHash) { throw 'Fixture changed strict production DLL' }
    Copy-Item -Path "$source/bin/x64/Release/UnitTests_Control/*" -Destination "$fixture/core" -Recurse -Force
    & $lock.tools.msbuild.path "$source/src/cascadia/UnitTests_Control/Control.UnitTests.vcxproj" @common "/p:OutDir=$fixture/core/" "/p:IntDir=$fixture/obj-core/" "/p:ForceImportBeforeCppTargets=$PSScriptRoot/TerminalNativePeer/FixtureCoreReferences.targets" "/bl:$evidence/core.binlog" 2>&1 | Tee-Object "$evidence/core.log"
    if ($LASTEXITCODE -ne 0) { throw 'Real ControlCore fixture build failed' }
    $normalAfter = @(Get-ChildItem -LiteralPath $normalOutput -Recurse -File | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{ path=[IO.Path]::GetRelativePath($normalOutput,$_.FullName); length=$_.Length; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    $normalAfter | ConvertTo-Json -Depth 4 | Set-Content "$evidence/normal-outputs-after.json"
    if (Compare-Object $normalBefore $normalAfter -Property path,length,sha256) { throw 'Isolated fixture/Core build changed normal native outputs' }
    $strictFinalHash = (Get-FileHash -LiteralPath $strict).Hash
    if ($strictFinalHash -cne $strictHash) { throw 'Core fixture changed strict production DLL' }
    Copy-Item -LiteralPath "$fixture/connection/TerminalConnection.dll" -Destination "$fixture/core/TerminalConnection.dll" -Force
    Copy-Item -LiteralPath "$fixture/connection/TerminalConnection.lib" -Destination "$fixture/core/TerminalConnection.lib" -Force
    $shared = @('ConnectorConnection.cpp','ConnectorConnection.h','ConnectorPipeClient.cpp','ConnectorPipeClient.h','ConnectorPipeEndpoint.cpp','ConnectorWire.cpp','ConnectorWire.h')
    $inputs = foreach ($name in $shared) {
        $overlay = Join-Path $root "tools/native-terminal-app/overlay/TerminalConnection/$name"
        $prepared = "$source/src/cascadia/TerminalConnection/$name"
        if ((Get-FileHash -LiteralPath $overlay).Hash -ne (Get-FileHash -LiteralPath $prepared).Hash) { throw "Prepared source differs: $name" }
        [pscustomobject]@{ name=$name;sha256=(Get-FileHash -LiteralPath $overlay).Hash }
    }
    @{ shared=$inputs; strictDll=$strictHash; strictDllAfterCore=$strictFinalHash; normalOutputsVerified=$normalAfter.Count; fixtureDll=(Get-FileHash "$fixture/core/TerminalConnection.dll").Hash; trustDelta='ConnectorParentTrust.cpp -> test-only FixtureParentTrust.cpp'; compiler=$lock.tools.compilerHostX86 } | ConvertTo-Json -Depth 8 | Set-Content "$evidence/inputs.json"
} finally {
    [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITECTURE',$adapterFixturePriorArchitecture,'Process')
}
"PASS: isolated recorded-trust DLL and actual ControlCore test-DLL built; strict production DLL unchanged. $fixture/core"
