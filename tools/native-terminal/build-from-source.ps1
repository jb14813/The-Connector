[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [Parameter(Mandatory)][string]$OutputRoot,
    [string]$Revision = '5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc',
    [string]$SourcePackageManifestPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repo 'tools/TerminalSourceInput.ps1')
$archiveMode = $PSBoundParameters.ContainsKey('SourcePackageManifestPath')
$lockPath = Join-Path $repo 'tools/native-terminal-app/source.lock.json'
$dependencyLockPath = Join-Path $repo 'tools/native-terminal-app/build-dependencies.lock.json'
$inventoryPath = Join-Path $PSScriptRoot 'inventory.json'
$patchPath = Join-Path $PSScriptRoot 'connector-host.patch'
if ($archiveMode) {
    $sourceProvenance = Assert-TerminalArchiveInput $SourceRoot $SourcePackageManifestPath $repo
    foreach ($input in @($PSCommandPath,(Join-Path $repo 'tools/TerminalSourceInput.ps1'),$lockPath,$dependencyLockPath,$inventoryPath,$patchPath)) {
        Assert-TerminalConnectorInput $input $repo $SourcePackageManifestPath
    }
}
$lock = Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
$SourceRoot = (Get-Item -LiteralPath $SourceRoot).FullName
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if ($Revision -cne $lock.upstreamCommit) { throw 'Revision does not match approved source lock.' }
if ($env:WindowsTerminalOfficialBuild) { throw 'WindowsTerminalOfficialBuild is forbidden.' }
$allowedOutput = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
if (-not $OutputRoot.StartsWith($allowedOutput,[StringComparison]::OrdinalIgnoreCase) -or
    $SourceRoot -ieq $OutputRoot -or $SourceRoot.StartsWith($OutputRoot + '\',[StringComparison]::OrdinalIgnoreCase) -or
    $OutputRoot.StartsWith($SourceRoot + '\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $OutputRoot)) {
    throw 'OutputRoot must be a new isolated artifacts directory outside SourceRoot.'
}
function Read-LegacyGit([string[]]$Arguments) {
    $result = & git -C $SourceRoot @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Legacy source Git validation failed.' }
    $result
}
if (-not $archiveMode) {
    if ((Read-LegacyGit @('rev-parse','HEAD')) -cne $Revision -or
        (Read-LegacyGit @('rev-parse',$lock.upstreamTag)) -cne $lock.upstreamTagObject -or
        @(Read-LegacyGit @('status','--porcelain','--untracked-files=all')).Count) { throw 'Legacy reconstruction requires the pristine pinned Git source and tag.' }
    foreach ($input in @($patchPath,$inventoryPath,$dependencyLockPath)) {
        & git -C $repo ls-files --error-unmatch -- $input | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Legacy build inputs must be tracked.' }
    }
    $sourceProvenance = @{mode='git';commit=$Revision;tag=$lock.upstreamTag;tagObject=$lock.upstreamTagObject}
}
foreach ($directory in @('bin','obj','packages')) {
    if (Test-Path -LiteralPath (Join-Path $SourceRoot $directory)) { throw "Legacy reconstruction requires fresh source without $directory; no prebuilt dependency borrowing." }
}
$buildSource = (& cmd.exe /d /c "for %I in (`"$SourceRoot`") do @echo %~sI").Trim()
if ($LASTEXITCODE -ne 0 -or $buildSource -match ' ' -or -not (Test-Path -LiteralPath $buildSource)) { throw 'Existing space-free short source spelling is required.' }
if (($SourceRoot + '\packages\Microsoft.Internal.Windows.Terminal.ThemeHelpers.' + $lock.themeHelpers.version + '\build\native\..\..\runtimes\win10-x64\lib\uap10.0\TerminalThemeHelpers.lib').Length -ge 260) {
    throw 'Use a shorter physical SourceRoot; nested native imports must remain below MAX_PATH.'
}
foreach ($name in @('msbuild','compilerHostX86','makeappx','mrmSupport')) {
    $tool = $lock.tools.$name
    $file = Get-Item -LiteralPath $tool.path
    if (-not $file.VersionInfo.FileVersion.StartsWith($tool.fileVersion,[StringComparison]::Ordinal) -or
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -cne $tool.sha256) { throw "Installed $name identity differs from source lock." }
}
$terminalNuget = Join-Path (Split-Path $SourceRoot -Parent) $lock.tools.nuget.fileName
if ((Get-FileHash -LiteralPath $terminalNuget -Algorithm SHA256).Hash -cne $lock.tools.nuget.sha256) { throw 'NuGet SHA256 mismatch.' }
$signature = Get-AuthenticodeSignature -LiteralPath $terminalNuget
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -cne $lock.tools.nuget.signerThumbprint) { throw 'NuGet signature identity mismatch.' }
$inventory = Get-Content -LiteralPath $inventoryPath -Raw | ConvertFrom-Json
$patchIdentity = @($inventory | Where-Object path -CEQ 'tools/native-terminal/connector-host.patch')
if ($patchIdentity.Count -ne 1 -or $patchIdentity[0].bytes -ne 15292 -or
    $patchIdentity[0].sha256 -cne '5FD9810BF3CCF3D04084CD0E7DC85319F7FEC2356F8EA0C792DE49A9A0613CCC' -or
    (Get-FileHash -LiteralPath $patchPath -Algorithm SHA256).Hash -cne $patchIdentity[0].sha256) { throw 'Legacy patch identity differs from reviewed inventory.' }
$postimages = @{
    'src/cascadia/TerminalControl/HwndTerminal.cpp'='B70F51DFE7CDAD4F5675D12D0096E504AD8FF47B37ACDFC0F5BBC14CCFA3AEF6'
    'src/cascadia/TerminalControl/HwndTerminal.hpp'='554BB997FCBC97D6E65BF4F9E8AAF5A1C69EDB44FA807141BD2ECAA5C96A17F0'
    'src/cascadia/WpfTerminalControl/NativeMethods.cs'='CC729477E3F42D384269CEA9FF91AAD24987F2BD4F3290459A953E112D3CECED'
    'src/cascadia/WpfTerminalControl/TerminalContainer.cs'='C07CECF97775B1EC94553B23C0FC1A829E4F6FBB83B10B6DC0C91C94CEBD46D5'
    'src/cascadia/WpfTerminalControl/TerminalControl.xaml.cs'='03105F70FB46D02817EEC858A1A28B43AA072068F789630E4FE5FD42D63F1703'
}
New-Item -ItemType Directory -Path $OutputRoot | Out-Null
Invoke-TerminalGitApply $SourceRoot $patchPath (Join-Path $OutputRoot 'connector-host-patch.log') -ArchiveMode:$archiveMode
foreach ($path in $postimages.Keys) {
    $bytes = [Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText((Join-Path $SourceRoot $path)).Replace("`r`n","`n"))
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $postimages[$path]) { throw "Legacy patched source postimage mismatch: $path" }
}
function Invoke-LegacyChecked([string]$Program,[string[]]$Arguments,[string]$LogName) {
    $log = Join-Path $OutputRoot $LogName
    & $Program @Arguments 2>&1 | Tee-Object -FilePath $log | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Legacy build command failed with exit $LASTEXITCODE; see $log" }
}
$startedUtc = [DateTime]::UtcNow
$savedRestore = $env:NUGET_RESTORE_MSBUILD_ARGS
$savedArchitecture = $env:PROCESSOR_ARCHITECTURE
Push-Location -LiteralPath $buildSource
try {
    $env:NUGET_RESTORE_MSBUILD_ARGS = '/p:Platform=x64'
    $env:PROCESSOR_ARCHITECTURE = 'x86'
    foreach ($input in @('build/packages.config','OpenConsole.sln','dep/nuget/packages.config')) {
        Invoke-LegacyChecked $terminalNuget @('restore',$input,'-ConfigFile','NuGet.Config','-PackagesDirectory','packages') (('restore-' + $input.Replace('/','-')) + '.log')
    }
    Assert-TerminalPackages (Join-Path $SourceRoot 'packages') $dependencyLockPath
    $compiler = Get-Item -LiteralPath $lock.tools.compilerHostX86.path
    $common = @('/p:Configuration=Release',"/p:SolutionDir=$buildSource\",'/m:1','/nr:false',
        "/p:VCToolsVersion=$($lock.vcToolsVersion)","/p:WindowsTargetPlatformVersion=$($lock.windowsTargetPlatformVersion)",
        "/p:CLToolPath=$($compiler.DirectoryName)","/p:CLToolExe=$($compiler.Name)")
    foreach ($project in @('src/host/proxy/Host.Proxy.vcxproj','src/cascadia/TerminalControl/dll/TerminalControl.vcxproj')) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        $selectionLog = "$name-effective-tools.json"
        Invoke-LegacyChecked $lock.tools.msbuild.path (@("$buildSource/$project",'/p:Platform=x64','-getProperty:VCToolsVersion,WindowsTargetPlatformVersion,CLToolPath,CLToolExe,WindowsSdkDir') + $common) $selectionLog
        $selection = (Get-Content -LiteralPath (Join-Path $OutputRoot $selectionLog) -Raw | ConvertFrom-Json).Properties
        if ($selection.VCToolsVersion -cne $lock.vcToolsVersion -or $selection.WindowsTargetPlatformVersion -cne $lock.windowsTargetPlatformVersion -or
            [IO.Path]::GetFullPath((Join-Path $selection.CLToolPath $selection.CLToolExe)) -ine [IO.Path]::GetFullPath($compiler.FullName) -or
            [IO.Path]::GetFullPath((Join-Path $selection.WindowsSdkDir "bin/$($selection.WindowsTargetPlatformVersion)/x64/MakeAppx.exe")) -ine [IO.Path]::GetFullPath($lock.tools.makeappx.path)) { throw 'Effective legacy tool selection differs from source lock.' }
        Invoke-LegacyChecked $lock.tools.msbuild.path (@("$buildSource/$project",'/t:Build','/p:Platform=x64',"/bl:$(Join-Path $OutputRoot "$name.binlog")") + $common) "$name.log"
    }
    $wpf = "$buildSource/src/cascadia/WpfTerminalControl/WpfTerminalControl.csproj"
    $wpfArguments = @($wpf,'/p:Platform=AnyCPU','/p:TargetFrameworks=net8.0-windows','/p:TargetFramework=net8.0-windows') + $common
    Invoke-LegacyChecked $lock.tools.msbuild.path ($wpfArguments + @('/t:Restore',"/p:RestoreConfigFile=$buildSource/NuGet.Config")) 'wpf-restore.log'
    Assert-TerminalPackages (Join-Path $SourceRoot 'packages') $dependencyLockPath -IncludeWpf
    Invoke-LegacyChecked $lock.tools.msbuild.path ($wpfArguments + @('/t:Build',"/bl:$(Join-Path $OutputRoot 'wpf.binlog')")) 'wpf-build.log'
    $controlDll = Join-Path $SourceRoot 'bin/x64/Release/Microsoft.Terminal.Control/Microsoft.Terminal.Control.dll'
    $wpfDll = Join-Path $SourceRoot 'bin/AnyCPU/Release/WpfTerminalControl/net8.0-windows/Microsoft.Terminal.Wpf.dll'
    $records = foreach ($path in @($controlDll,$wpfDll)) {
        $file = Get-Item -LiteralPath $path
        if ($file.LastWriteTimeUtc -lt $startedUtc -or $file.Length -eq 0) { throw 'Legacy output is stale or empty.' }
        @{path=$file.FullName;length=$file.Length;sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}
    }
    [ordered]@{controlDll=$controlDll;wpfDll=$wpfDll;source=$sourceProvenance;patchSha256=$patchIdentity[0].sha256;
        outputs=@($records);finishedUtc=[DateTime]::UtcNow.ToString('o');purpose='Fresh managed-build dependencies only; not runtime deployment.'} |
        ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $OutputRoot 'build-result.json') -Encoding utf8NoBOM
    Copy-Item -LiteralPath $dependencyLockPath -Destination (Join-Path $OutputRoot 'build-dependencies.lock.json')
}
finally { $env:NUGET_RESTORE_MSBUILD_ARGS=$savedRestore; $env:PROCESSOR_ARCHITECTURE=$savedArchitecture; Pop-Location }
