param([string]$Source = (Join-Path $PSScriptRoot '../../artifacts/native-shell-7.8.0/source'))
$ErrorActionPreference = 'Stop'
$Source = (Resolve-Path -LiteralPath $Source).Path
$buildSource = (& cmd.exe /d /c "for %I in (`"$Source`") do @echo %~sI").Trim()
if ($buildSource -match ' ' -or -not (Test-Path -LiteralPath $buildSource)) { throw 'Existing short source path is required.' }
if ($env:WindowsTerminalOfficialBuild) { throw 'Do not enable Microsoft-specific official signing settings.' }
$msbuild = 'C:/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/MSBuild/Current/Bin/MSBuild.exe'
$pin = & git -C $Source rev-parse HEAD
if ($pin -ne '5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc') { throw 'Unexpected upstream revision.' }
$patchPath = Join-Path $PSScriptRoot 'connector-host.patch'
& git -C $Source apply --reverse --check $patchPath
if ($LASTEXITCODE -ne 0) { throw 'Required Connector safety patch is not applied to the pinned source.' }
# Run only after the pinned stock Host.Proxy + control build. These three projects
# contain the patch; unchanged dependencies are intentionally not rebuilt here.
$projects = @(
    'src/cascadia/TerminalControl/TerminalControlLib.vcxproj',
    'src/cascadia/TerminalControl/dll/TerminalControl.vcxproj',
    'src/cascadia/WpfTerminalControl/WpfTerminalControl.csproj'
)
Push-Location -LiteralPath $buildSource
try {
    foreach ($project in $projects) {
        $platform = if ($project.EndsWith('.csproj')) { 'AnyCPU' } else { 'x64' }
        & $msbuild "$buildSource/$project" /t:Build /p:Configuration=Release "/p:Platform=$platform" "/p:SolutionDir=$buildSource\" /p:BuildProjectReferences=false /m:1 /nr:false
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
    }
}
finally { Pop-Location }
