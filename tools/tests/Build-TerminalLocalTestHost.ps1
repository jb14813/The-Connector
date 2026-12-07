[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvidenceName,
    [string]$NativeSourceRoot,
    [switch]$Rebuild
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$localTestRepo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$localTestSource = if ($NativeSourceRoot) { [IO.Path]::GetFullPath($NativeSourceRoot) } else { Join-Path $localTestRepo 'artifacts/wt790' }
$localTestLock = Get-Content (Join-Path $localTestRepo 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
$localTestEvidence = [IO.Path]::GetFullPath((Join-Path $localTestRepo "artifacts/native-terminal-7.9.0/$EvidenceName"))
if (-not $localTestEvidence.StartsWith((Join-Path $localTestRepo 'artifacts/native-terminal-7.9.0/') ,[StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $localTestEvidence)) { throw 'Use a new task evidence directory' }
foreach ($tool in @($localTestLock.tools.msbuild,$localTestLock.tools.compilerHostX86,$localTestLock.tools.makeappx,$localTestLock.tools.mrmSupport)) {
    if ((Get-FileHash -LiteralPath $tool.path).Hash -cne $tool.sha256) { throw 'Locked TestHost build tool differs' }
}
$localTestCommit = & git -C $localTestSource rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $localTestCommit -cne $localTestLock.upstreamCommit) { throw 'Native source pin differs' }
$localTestPostimages = @{}
foreach ($patch in $localTestLock.patches) {
    $patchText = [IO.File]::ReadAllText((Join-Path "$localTestRepo/tools/native-terminal-app" $patch.input)).Replace("`r`n","`n")
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($patchText))) -cne $patch.sha256Lf) { throw 'Patch input differs' }
    foreach ($postimage in $patch.outputs) { $localTestPostimages[$postimage.path] = $postimage.sha256Lf }
}
foreach ($postimage in $localTestPostimages.GetEnumerator()) {
    $sourceText = [IO.File]::ReadAllText((Join-Path $localTestSource $postimage.Key)).Replace("`r`n","`n")
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($sourceText))) -cne $postimage.Value) { throw "Prepared postimage differs: $($postimage.Key)" }
}
foreach ($overlay in $localTestLock.overlays) {
    if ((Get-FileHash (Join-Path "$localTestRepo/tools/native-terminal-app" $overlay.input)).Hash -cne $overlay.sha256 -or
        (Get-FileHash (Join-Path $localTestSource $overlay.target)).Hash -cne $overlay.sha256) { throw 'Prepared overlay differs' }
}
$localTestChanged = @(& git -C $localTestSource diff HEAD --name-only)
if ($LASTEXITCODE -ne 0) { throw 'Cannot validate prepared modifications' }
foreach ($changed in $localTestChanged) { if (-not $localTestPostimages.ContainsKey($changed)) { throw "Unapproved prepared modification: $changed" } }
New-Item -ItemType Directory -Path $localTestEvidence | Out-Null
$localTestCommon = @('/p:Configuration=Release','/p:Platform=x64',"/p:SolutionDir=$localTestSource\",'/p:BuildProjectReferences=false',
    "/p:VCToolsVersion=$($localTestLock.vcToolsVersion)","/p:WindowsTargetPlatformVersion=$($localTestLock.windowsTargetPlatformVersion)",
    "/p:CLToolPath=$(Split-Path $localTestLock.tools.compilerHostX86.path -Parent)",'/p:CLToolExe=cl.exe','/m:1','/nr:false',
    '/p:GenerateAppxPackageOnBuild=false','/p:AppxPackageSigningEnabled=false')
$localTestPreviousArchitecture = [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE','Process')
try {
    [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITECTURE','x86','Process')
    foreach ($step in @(
        @{ Project='TerminalApp/TerminalAppLib.vcxproj'; Log='terminal-app-lib' },
        @{ Project='TerminalApp/dll/TerminalApp.vcxproj'; Log='terminal-app-dll' },
        @{ Project='LocalTests_TerminalApp/TerminalApp.LocalTests.vcxproj'; Log='local-tests' },
        @{ Project='LocalTests_TerminalApp/TestHostApp/TestHostApp.vcxproj'; Log='test-host' }
    )) {
        $project = "$localTestSource/src/cascadia/$($step.Project)"
        & $localTestLock.tools.msbuild.path $project @localTestCommon '-getProperty:VCToolsVersion,WindowsTargetPlatformVersion,CLToolPath,CLToolExe,WindowsSdkDir,TargetPath,TargetDir,OutDir,IntDir,GenerateAppxPackageOnBuild,AppxPackageSigningEnabled' 2>&1 |
            Tee-Object "$localTestEvidence/$($step.Log)-effective.json"
        if ($LASTEXITCODE -ne 0) { throw 'TestHost effective tool evaluation failed' }
        $effective = (Get-Content "$localTestEvidence/$($step.Log)-effective.json" -Raw | ConvertFrom-Json).Properties
        if ($effective.VCToolsVersion -cne $localTestLock.vcToolsVersion -or
            $effective.WindowsTargetPlatformVersion -cne $localTestLock.windowsTargetPlatformVersion -or
            [IO.Path]::GetFullPath((Join-Path $effective.CLToolPath $effective.CLToolExe)) -ine [IO.Path]::GetFullPath($localTestLock.tools.compilerHostX86.path) -or
            [IO.Path]::GetFullPath((Join-Path $effective.WindowsSdkDir "bin/$($effective.WindowsTargetPlatformVersion)/x64/MakeAppx.exe")) -ine [IO.Path]::GetFullPath($localTestLock.tools.makeappx.path)) { throw 'Effective TestHost tools differ' }
        $buildTarget = if ($Rebuild) { '/t:Rebuild' } else { '/t:Build' }
        & $localTestLock.tools.msbuild.path $project @localTestCommon $buildTarget "/bl:$localTestEvidence/$($step.Log).binlog" 2>&1 |
            Tee-Object "$localTestEvidence/$($step.Log).log"
        if ($LASTEXITCODE -ne 0) { throw "Canonical project build failed: $($step.Project)" }
    }
} finally {
    [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITECTURE',$localTestPreviousArchitecture,'Process')
}
'BUILD ONLY: production TerminalAppLib/DLL and canonical LocalTests/TestHostApp; no activation, deployment, registration, signing or tests requested.'
