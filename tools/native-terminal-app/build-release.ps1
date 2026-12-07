[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [Parameter(Mandatory)][string]$OutputRoot,
    [Parameter(Mandatory)][string]$Revision,
    [switch]$WireTestsOnly,
    [string]$SourcePackageManifestPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'source.lock.json') -Raw | ConvertFrom-Json
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repo 'tools/TerminalSourceInput.ps1')
$archiveMode = $PSBoundParameters.ContainsKey('SourcePackageManifestPath')
$dependencyLockPath = Join-Path $PSScriptRoot 'build-dependencies.lock.json'
if ($archiveMode) {
    $sourceProvenance = Assert-TerminalArchiveInput -SourceRoot $SourceRoot -SourcePackageManifestPath $SourcePackageManifestPath -ConnectorRoot $repo
    foreach ($input in @($PSCommandPath, (Join-Path $repo 'tools/TerminalSourceInput.ps1'),$dependencyLockPath)) {
        Assert-TerminalConnectorInput $input $repo $SourcePackageManifestPath
    }
}
[xml]$connectorProject = Get-Content -LiteralPath (Join-Path $repo 'TheConnectorApp/TheConnectorApp.csproj') -Raw
foreach ($property in @('AssemblyVersion','FileVersion','Version','AssemblyInformationalVersion','InformationalVersion')) {
    $node = $connectorProject.SelectSingleNode("//PropertyGroup/$property")
    $expectedVersion = if ($property -in @('AssemblyVersion','FileVersion')) {
        $lock.connectorVersion
    } else {
        ([version]$lock.connectorVersion).ToString(3)
    }
    if (-not $node -or $node.InnerText -cne $expectedVersion) { throw "Connector version input differs: $property" }
}
$SourceRoot = (Get-Item -LiteralPath $SourceRoot).FullName
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if ($env:WindowsTerminalOfficialBuild) { throw 'WindowsTerminalOfficialBuild is forbidden.' }
if ($Revision -cne $lock.upstreamCommit) { throw 'Revision does not match approved source lock.' }
$artifactPrefix = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts')) + [IO.Path]::DirectorySeparatorChar
if (-not $OutputRoot.StartsWith($artifactPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    $SourceRoot.StartsWith($OutputRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    $OutputRoot.StartsWith($SourceRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $OutputRoot)) { throw 'OutputRoot must be a new isolated artifacts directory outside SourceRoot.' }
function Invoke-Checked([string]$program, [string[]]$arguments, [string]$log) {
    & $program @arguments 2>&1 | Tee-Object -FilePath $log | Out-Host
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw "$program failed with exit $code; see $log" }
}
function Invoke-NativeMsbuild([string[]]$arguments, [string]$log) {
    # The locked Current/Bin MSBuild host is x86. Appx's SDK lookup requires
    # this standard process environment value, absent in some agent hosts.
    $savedArchitecture = $env:PROCESSOR_ARCHITECTURE
    try {
        $env:PROCESSOR_ARCHITECTURE = 'x86'
        $compiler = Get-Item -LiteralPath $lock.tools.compilerHostX86.path
        $pinnedArguments = $arguments + @("/p:VCToolsVersion=$($lock.vcToolsVersion)",
            "/p:WindowsTargetPlatformVersion=$($lock.windowsTargetPlatformVersion)",
            "/p:CLToolPath=$($compiler.DirectoryName)", "/p:CLToolExe=$($compiler.Name)")
        Invoke-Checked $lock.tools.msbuild.path $pinnedArguments $log
    }
    finally { $env:PROCESSOR_ARCHITECTURE = $savedArchitecture }
}
function Assert-NativeToolSelection($selection) {
    $compilerPath = [IO.Path]::GetFullPath((Join-Path $selection.CLToolPath $selection.CLToolExe))
    $sdkToolPath = Join-Path $selection.WindowsSdkDir "bin/$($selection.WindowsTargetPlatformVersion)/x64/MakeAppx.exe"
    if ($selection.VCToolsVersion -cne $lock.vcToolsVersion -or
        $selection.WindowsTargetPlatformVersion -cne $lock.windowsTargetPlatformVersion -or
        $compilerPath -ine [IO.Path]::GetFullPath($lock.tools.compilerHostX86.path) -or
        [IO.Path]::GetFullPath($sdkToolPath) -ine [IO.Path]::GetFullPath($lock.tools.makeappx.path)) {
        throw 'Effective MSBuild compiler/SDK differs from the checked source lock.'
    }
    foreach ($tool in @($lock.tools.compilerHostX86,$lock.tools.makeappx)) {
        if ((Get-FileHash -LiteralPath $tool.path -Algorithm SHA256).Hash -ne $tool.sha256) { throw 'Effective tool identity changed after prerequisite validation.' }
    }
}
function Read-Git([string[]]$arguments) {
    $result = & git -C $SourceRoot @arguments
    if ($LASTEXITCODE -ne 0) { throw "Source git validation failed: $arguments" }
    return $result
}
function Assert-NativeRuntimeIdentity([string]$executable) {
    $identity = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable)
    if ($identity.FileVersion -cne $lock.connectorVersion -or
        $identity.ProductVersion -cne ([version]$lock.connectorVersion).ToString(3) -or
        $identity.OriginalFilename -cne 'TheConnector.Terminal.exe' -or
        $identity.FileDescription -cne 'The Connector Terminal') { throw 'Native executable version/branding differs from locked Connector revision.' }
}
function Get-TextHashLf([string]$path) {
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($path).Replace("`r`n","`n"))))
}
if (-not $archiveMode -and ((Read-Git @('rev-parse','HEAD')) -cne $Revision -or
    (Read-Git @('rev-parse',$lock.upstreamTag)) -cne $lock.upstreamTagObject)) { throw 'Source commit/tag object mismatch.' }
if (-not $archiveMode) { $sourceProvenance = @{mode='git';commit=$Revision;tag=$lock.upstreamTag;tagObject=$lock.upstreamTagObject} }
$allowedPatchedFiles = @{}
$approvedIntermediateHashes = @{}
foreach ($patch in $lock.patches) { foreach ($file in $patch.outputs) {
    $allowedPatchedFiles[$file.path] = $file.sha256Lf # the last ordered postimage wins
    if (-not $approvedIntermediateHashes.ContainsKey($file.path)) { $approvedIntermediateHashes[$file.path] = @() }
    $approvedIntermediateHashes[$file.path] += $file.sha256Lf
} }
foreach ($changed in $(if ($archiveMode) { @() } else { @(Read-Git @('diff','HEAD','--name-only')) })) {
    if (-not $allowedPatchedFiles.ContainsKey($changed) -or (Get-TextHashLf (Join-Path $SourceRoot $changed)) -notin $approvedIntermediateHashes[$changed]) { throw "Source has an unapproved tracked modification: $changed" }
}
$finalPostimagesPresent = -not $archiveMode -and @($allowedPatchedFiles.Keys | Where-Object { (Get-TextHashLf (Join-Path $SourceRoot $_)) -ne $allowedPatchedFiles[$_] }).Count -eq 0
$terminalBuildSource = (& cmd.exe /d /c "for %I in (`"$SourceRoot`") do @echo %~sI").Trim()
if ($LASTEXITCODE -ne 0 -or $terminalBuildSource -match ' ' -or -not (Test-Path -LiteralPath $terminalBuildSource)) { throw 'Existing space-free 8.3 source spelling is required; machine policy must not be changed.' }
$themeImportPath = $SourceRoot + '\packages\Microsoft.Internal.Windows.Terminal.ThemeHelpers.' + $lock.themeHelpers.version + '\build\native\..\..\runtimes\win10-x64\lib\uap10.0\TerminalThemeHelpers.lib'
if ($themeImportPath.Length -ge 260) {
    throw "Expanded ThemeHelpers import path is $($themeImportPath.Length) characters (native linker limit is below 260). Use a shorter actual source root such as artifacts/wt790, retaining existing 8.3 policy. Short SolutionDir alone cannot fix nested DesktopBridge imports."
}
foreach ($name in @('msbuild','compiler','compilerHostX86','makeappx','mrmSupport')) {
    $tool = $lock.tools.$name
    $actual = Get-Item -LiteralPath $tool.path
    if (-not $actual.VersionInfo.FileVersion.StartsWith($tool.fileVersion, [StringComparison]::Ordinal) -or
        (Get-FileHash -LiteralPath $actual.FullName -Algorithm SHA256).Hash -ne $tool.sha256) { throw "Installed $name identity differs from source lock." }
}
$terminalNuget = Join-Path (Split-Path $SourceRoot -Parent) $lock.tools.nuget.fileName
if (-not (Test-Path -LiteralPath $terminalNuget)) { throw "Place the existing approved NuGet input at $terminalNuget" }
if ((Get-FileHash -LiteralPath $terminalNuget -Algorithm SHA256).Hash -ne $lock.tools.nuget.sha256) { throw 'NuGet SHA256 mismatch.' }
$signature = Get-AuthenticodeSignature -LiteralPath $terminalNuget
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $lock.tools.nuget.signerThumbprint) { throw 'NuGet signature identity mismatch.' }
if (Test-Path -LiteralPath (Join-Path $SourceRoot 'src/cascadia/CascadiaPackage/CascadiaPackage_TemporaryKey.pfx')) { throw 'Temporary package-signing key is forbidden for this build-only gate.' }
New-Item -ItemType Directory -Path $OutputRoot | Out-Null
$lock | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $OutputRoot 'source.lock.json') -Encoding utf8NoBOM
@{ source = $SourceRoot; sourceProvenance = $sourceProvenance; shortSource = $terminalBuildSource; revision = $Revision; startedUtc = [DateTime]::UtcNow.ToString('o'); deployableConnectorCompanion = $false } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputRoot 'build-start.json') -Encoding utf8NoBOM
foreach ($overlay in $lock.overlays) {
    $inputPath = Join-Path $PSScriptRoot $overlay.input
    if ($archiveMode) { Assert-TerminalConnectorInput $inputPath $repo $SourcePackageManifestPath }
    else {
        & git -C $repo ls-files --error-unmatch -- $inputPath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Overlay must be tracked.' }
    }
    if ((Get-FileHash -LiteralPath $inputPath -Algorithm SHA256).Hash -ne $overlay.sha256) { throw 'Overlay must have locked SHA256.' }
    $target = [IO.Path]::GetFullPath((Join-Path $SourceRoot $overlay.target))
    if (-not $target.StartsWith($SourceRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Overlay target escapes source.' }
    Copy-Item -LiteralPath $inputPath -Destination $target
}
foreach ($patch in $lock.patches) {
    $inputPath = Join-Path $PSScriptRoot $patch.input
    if ($archiveMode) { Assert-TerminalConnectorInput $inputPath $repo $SourcePackageManifestPath }
    else {
        & git -C $repo ls-files --error-unmatch -- $inputPath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Patch must be tracked.' }
    }
    if ((Get-TextHashLf $inputPath) -ne $patch.sha256Lf) { throw 'Patch must have locked LF-normalized SHA256.' }
    $alreadyApplied = $finalPostimagesPresent -or @($patch.outputs | Where-Object { (Get-TextHashLf (Join-Path $SourceRoot $_.path)) -ne $_.sha256Lf }).Count -eq 0
    if (-not $alreadyApplied) {
        Invoke-TerminalGitApply -SourceRoot $SourceRoot -PatchPath $inputPath -LogPath (Join-Path $OutputRoot ($patch.input + '.log')) -ArchiveMode:$archiveMode
    }
    foreach ($file in $patch.outputs) {
        if (-not $finalPostimagesPresent -and (Get-TextHashLf (Join-Path $SourceRoot $file.path)) -ne $file.sha256Lf) { throw "Patched source postimage mismatch: $($file.path)" }
    }
    "Verified tracked patch $($patch.input); alreadyApplied=$alreadyApplied" | Add-Content -LiteralPath (Join-Path $OutputRoot 'patch-evidence.log')
}
foreach ($path in $allowedPatchedFiles.Keys) {
    if ((Get-TextHashLf (Join-Path $SourceRoot $path)) -ne $allowedPatchedFiles[$path]) { throw "Final ordered patch postimage mismatch: $path" }
}
# Reuse the pinned upstream renderer before packaging, never replace frozen runtime bytes.
foreach ($input in @($lock.noticeGeneration.input,$lock.noticeGeneration.script)) {
    if ((Get-TextHashLf (Join-Path $SourceRoot $input.path)) -cne $input.sha256Lf) { throw 'Notice source/renderer script differs from lock.' }
}
foreach ($tool in @($lock.noticeGeneration.host,$lock.noticeGeneration.renderer)) {
    if ((Get-FileHash -LiteralPath $tool.path).Hash -cne $tool.sha256) { throw 'Installed notice renderer differs from lock.' }
}
$noticePath = Join-Path $SourceRoot $lock.noticeGeneration.output.path
Invoke-Checked $lock.noticeGeneration.host.path @('-NoProfile','-File',(Join-Path $SourceRoot $lock.noticeGeneration.script.path),
    '-MarkdownNoticePath',(Join-Path $SourceRoot $lock.noticeGeneration.input.path),'-OutputPath',$noticePath) (Join-Path $OutputRoot 'notice-generation.log')
if ((Get-TextHashLf $noticePath) -cne $lock.noticeGeneration.output.sha256Lf) { throw 'Generated notice postimage differs from lock.' }
@{ inputs = $lock.noticeGeneration; outputSha256 = (Get-FileHash -LiteralPath $noticePath).Hash } |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputRoot 'notice-generation.json') -Encoding utf8NoBOM
$savedRestore = $env:NUGET_RESTORE_MSBUILD_ARGS
$packageOutput = Join-Path $OutputRoot 'msix'
New-Item -ItemType Directory -Path $packageOutput | Out-Null
$buildStarted = [DateTime]::UtcNow
Push-Location -LiteralPath $terminalBuildSource
try {
    $env:NUGET_RESTORE_MSBUILD_ARGS = '/p:Platform=x64'
    Invoke-Checked $terminalNuget @('restore','build/packages.config','-ConfigFile','NuGet.Config','-PackagesDirectory','packages') (Join-Path $OutputRoot 'restore-build.log')
    Invoke-Checked $terminalNuget @('restore','OpenConsole.sln','-ConfigFile','NuGet.Config','-PackagesDirectory','packages') (Join-Path $OutputRoot 'restore-solution.log')
    Invoke-Checked $terminalNuget @('restore','dep/nuget/packages.config','-ConfigFile','NuGet.Config','-PackagesDirectory','packages') (Join-Path $OutputRoot 'restore-native.log')
    Assert-TerminalPackages -PackagesRoot (Join-Path $SourceRoot 'packages') -LockPath $dependencyLockPath
    Copy-Item -LiteralPath $dependencyLockPath -Destination (Join-Path $OutputRoot 'build-dependencies.lock.json')
    # Evaluate the real native projects using the same globally pinned invocation
    # helper as both builds; retain effective paths and reject identity drift.
    foreach ($project in @('src/host/proxy/Host.Proxy.vcxproj','src/cascadia/WindowsTerminal/WindowsTerminal.vcxproj')) {
        $selectionLog = Join-Path $OutputRoot (([IO.Path]::GetFileNameWithoutExtension($project)) + '-effective-tools.json')
        Invoke-NativeMsbuild @("$terminalBuildSource/$project",'/p:Configuration=Release','/p:Platform=x64',"/p:SolutionDir=$terminalBuildSource\",
            '-getProperty:VCToolsVersion,WindowsTargetPlatformVersion,CLToolPath,CLToolExe,WindowsSdkDir') $selectionLog
        Assert-NativeToolSelection ((Get-Content -LiteralPath $selectionLog -Raw | ConvertFrom-Json).Properties)
    }
    if ($WireTestsOnly) {
        $testProject = "$terminalBuildSource/src/cascadia/ut_app/TerminalApp.UnitTests.vcxproj"
        $selectionLog = Join-Path $OutputRoot 'wire-tests-effective-tools.json'
        Invoke-NativeMsbuild @($testProject,'/p:Configuration=Release','/p:Platform=x64',"/p:SolutionDir=$terminalBuildSource\",
            '-getProperty:VCToolsVersion,WindowsTargetPlatformVersion,CLToolPath,CLToolExe,WindowsSdkDir') $selectionLog
        Assert-NativeToolSelection ((Get-Content -LiteralPath $selectionLog -Raw | ConvertFrom-Json).Properties)
        Invoke-NativeMsbuild @($testProject,'/t:Build','/p:Configuration=Release','/p:Platform=x64',"/p:SolutionDir=$terminalBuildSource\",
            '/m:1','/nr:false',"/bl:$(Join-Path $OutputRoot 'wire-tests.binlog')") (Join-Path $OutputRoot 'wire-tests-build.log')
        $testDirectory = Join-Path $SourceRoot 'bin/x64/Release/UnitTests_TerminalApp'
        Push-Location -LiteralPath $testDirectory
        try {
            Invoke-Checked (Join-Path $testDirectory 'TE.exe') @((Join-Path $testDirectory 'Terminal.App.Unit.Tests.dll'),'/name:*ConnectorWireTests*') (Join-Path $OutputRoot 'wire-tests.log')
        }
        finally { Pop-Location }
        @{ fixture = 'ConnectorWireTests'; finishedUtc = [DateTime]::UtcNow.ToString('o'); testOnly = $true; deployableConnectorCompanion = $false } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputRoot 'wire-tests-result.json') -Encoding utf8NoBOM
        return
    }
    # Relative project inputs are expanded from the native cwd to the long path.
    # Preserve the existing short spelling in MSBuildThisFileDirectory as well.
    Invoke-NativeMsbuild @("$terminalBuildSource/src/host/proxy/Host.Proxy.vcxproj",'/t:Build','/p:Configuration=Release','/p:Platform=x64',"/p:SolutionDir=$terminalBuildSource\",'/m:1','/nr:false',"/bl:$(Join-Path $OutputRoot 'host-proxy.binlog')") (Join-Path $OutputRoot 'host-proxy.log')
    Invoke-NativeMsbuild @("$terminalBuildSource/OpenConsole.sln",'/t:Terminal\CascadiaPackage','/p:Configuration=Release','/p:Platform=x64','/p:AppxSymbolPackageEnabled=false',"/p:SolutionDir=$terminalBuildSource\", "/p:AppxPackageDir=$packageOutput\",'/m:1','/nr:false',"/bl:$(Join-Path $OutputRoot 'terminal-package.binlog')") (Join-Path $OutputRoot 'terminal-package.log')
    $newPackages = @(Get-ChildItem -LiteralPath $packageOutput -Filter '*.msix' -File -Recurse | Where-Object { $_.LastWriteTimeUtc -ge $buildStarted })
    if ($newPackages.Count -ne 1) { throw "Expected one newly generated MSIX, found $($newPackages.Count). No stale glob fallback allowed." }
    $validatedNewMsix = $newPackages[0].FullName
    $archive = [IO.Compression.ZipFile]::OpenRead($validatedNewMsix)
    try {
        $entry = $archive.GetEntry('AppxManifest.xml')
        if (-not $entry) { throw 'New package lacks AppxManifest.xml.' }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$appManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    }
    finally { $archive.Dispose() }
    $identity = $appManifest.Package.Identity
    if ($identity.Name -cne $lock.packageIdentity -or $identity.Version -cne $lock.packageVersion -or
        $identity.Publisher -cne $lock.packagePublisher -or $identity.ProcessorArchitecture -cne 'x64') { throw "Unexpected new MSIX identity: $($identity.OuterXml)" }
    if ($appManifest.Package.Applications.Application.Executable -cne 'TheConnector.Terminal.exe') { throw 'Generated package points to the wrong native host.' }
    foreach ($extension in $appManifest.SelectNodes("//*[local-name()='Extension']")) {
        if ($extension.Category -in @('windows.appExecutionAlias','windows.startupTask','windows.appExtensionHost','windows.appExtension',
            'windows.comInterface','windows.comServer','windows.fileExplorerContextMenus')) { throw 'Generated package retained denied external activation.' }
    }
    @{ path = $validatedNewMsix; sha256 = (Get-FileHash -LiteralPath $validatedNewMsix -Algorithm SHA256).Hash; identity = $identity.OuterXml } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputRoot 'validated-package.json') -Encoding utf8NoBOM
    $isolatedOutput = Join-Path $OutputRoot 'distribution'
    # Run the unmodified upstream script in its normal scope, not under this
    # wrapper's StrictMode; retain an independently checked process exit status.
    Invoke-Checked (Join-Path $PSHOME 'pwsh.exe') @('-NoProfile','-File',"$terminalBuildSource/build/scripts/New-UnpackagedTerminalDistribution.ps1",'-TerminalAppX',$validatedNewMsix,'-XamlAppX',"$terminalBuildSource/packages/Microsoft.UI.Xaml.2.8.4/tools/AppX/x64/Release/Microsoft.UI.Xaml.2.8.appx",'-Destination',$isolatedOutput,'-MakeAppxPath',$lock.tools.makeappx.path,'-PortableMode:$false') (Join-Path $OutputRoot 'unpackaged.log')
    $zips = @(Get-ChildItem -LiteralPath $isolatedOutput -Filter '*.zip' -File)
    if ($zips.Count -ne 1) { throw 'Expected one new isolated unpackaged ZIP.' }
    $expanded = Join-Path $OutputRoot 'unpackaged'
    [IO.Compression.ZipFile]::ExtractToDirectory($zips[0].FullName, $expanded)
    $runtimeDirs = @(Get-ChildItem -LiteralPath $expanded -Directory)
    if ($runtimeDirs.Count -ne 1) { throw 'Unexpected unpackaged runtime root.' }
    $runtime = $runtimeDirs[0].FullName
    if (Test-Path -LiteralPath (Join-Path $runtime '.portable')) { throw 'Portable mode marker unexpectedly present.' }
    $required = @('TheConnector.Terminal.exe','TerminalApp.dll','Microsoft.Terminal.Control.dll','TerminalConnection.dll','Microsoft.Terminal.Settings.Model.dll','Microsoft.Terminal.Settings.Editor.dll','Microsoft.Terminal.UI.dll','Microsoft.Terminal.UI.Markdown.dll','Microsoft.UI.Xaml.dll','resources.pri','NOTICE.html')
    foreach ($name in $required) { if (-not (Test-Path -LiteralPath (Join-Path $runtime $name))) { throw "Initial full closure missing $name" } }
    Assert-NativeRuntimeIdentity (Join-Path $runtime 'TheConnector.Terminal.exe')
    if ((Get-TextHashLf (Join-Path $runtime 'NOTICE.html')) -cne $lock.noticeGeneration.output.sha256Lf) { throw 'Packaged runtime notices differ from generated source.' }
    if (-not (Get-ChildItem -LiteralPath $runtime -Recurse -File | Where-Object Name -like '*ThemeHelpers*')) { throw 'Retained ThemeHelpers missing.' }
    $records = foreach ($file in Get-ChildItem -LiteralPath $runtime -File -Recurse | Sort-Object FullName) {
        $sig = Get-AuthenticodeSignature -LiteralPath $file.FullName
        $relative = [IO.Path]::GetRelativePath($runtime,$file.FullName).Replace('\','/')
        [ordered]@{ path = $relative; bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            machine = $(if ($file.Extension -in @('.exe','.dll')) { 'x64' } else { 'none' })
            origin = 'pinned upstream full-app unpackaged distribution'
            signerIdentity = $(if ($sig.SignerCertificate) { 'sha1:' + $sig.SignerCertificate.Thumbprint } else { 'unsigned' })
            licenseStatus = $(if ($file.Name -like '*ThemeHelpers*') { $lock.themeHelpers.licenseStatus } else { 'closure-review-pending' }) }
    }
    $manifestPath = Join-Path $OutputRoot 'runtime-manifest.json'
    [ordered]@{ schemaVersion = 1; connectorVersion = $lock.connectorVersion; upstreamCommit = $Revision; files = @($records) } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
    & (Join-Path $PSScriptRoot 'Test-RuntimeManifest.ps1') -RuntimeRoot $runtime -ManifestPath $manifestPath
    @{ runtimeRoot = $runtime; source = $sourceProvenance; finishedUtc = [DateTime]::UtcNow.ToString('o'); deployableConnectorCompanion = $false; closureStatus = 'full initial closure retained; runtime and license acceptance pending' } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputRoot 'build-result.json') -Encoding utf8NoBOM
}
finally {
    $env:NUGET_RESTORE_MSBUILD_ARGS = $savedRestore
    Pop-Location
}
