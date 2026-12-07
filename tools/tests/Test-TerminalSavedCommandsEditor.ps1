[CmdletBinding()]
param([Parameter(Mandatory)][string]$NativeSourceRoot,[Parameter(Mandatory)][string]$EvidenceDirectory)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$evidence=[IO.Path]::GetFullPath($EvidenceDirectory)
if (-not $evidence.StartsWith((Join-Path $repo 'artifacts')+'\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path $evidence)) { throw 'Use a fresh evidence directory below this checkout artifacts.' }
$lock=Get-Content (Join-Path $repo 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
if ((Get-FileHash $lock.tools.compiler.path).Hash -cne $lock.tools.compiler.sha256) {throw 'Pinned compiler differs'}
$source=[IO.Path]::GetFullPath($NativeSourceRoot)
$wil=Join-Path $source 'packages/Microsoft.Windows.ImplementationLibrary.1.0.240122.1/include'
if (-not (Test-Path $wil)) {throw 'Use the prepared native source with its locked WIL package'}
$vc=[IO.Path]::GetFullPath((Join-Path (Split-Path $lock.tools.compiler.path -Parent) '../../..'))
$sdk='C:\Program Files (x86)\Windows Kits\10'
$version=$lock.windowsTargetPlatformVersion
New-Item -ItemType Directory -Path $evidence | Out-Null
$manifest=Join-Path $evidence 'DesktopEditor.manifest'
Copy-Item (Join-Path $source 'src/cascadia/WindowsTerminal/WindowsTerminal.manifest') $manifest
$includes=@("$vc/include","$sdk/Include/$version/ucrt","$sdk/Include/$version/shared","$sdk/Include/$version/um","$sdk/Include/$version/winrt","$sdk/Include/$version/cppwinrt",$wil)
$arguments=@('/nologo','/std:c++20','/EHsc','/DWIN32_LEAN_AND_MEAN','/DNOMINMAX')+@($includes | ForEach-Object {"/I$_"})+@(
    "$PSScriptRoot/TerminalSavedCommandsEditor/DesktopEditor.cpp","/Fe:$evidence/DesktopEditor.exe","/Fo:$evidence/DesktopEditor.obj",
    '/link','/MANIFEST:EMBED',"/MANIFESTINPUT:$manifest","/LIBPATH:$vc/lib/x64","/LIBPATH:$sdk/Lib/$version/um/x64","/LIBPATH:$sdk/Lib/$version/ucrt/x64",'windowsapp.lib','user32.lib')
$previousPath=$env:PATH
try {
    $env:PATH="$sdk/bin/$version/x64;"+$env:PATH
    & $lock.tools.compiler.path @arguments 2>&1 | Tee-Object (Join-Path $evidence 'build.log')
    if ($LASTEXITCODE) {throw 'Desktop editor regression build failed'}
    & (Join-Path $evidence 'DesktopEditor.exe') 2>&1 | Tee-Object (Join-Path $evidence 'tests.log')
    if ($LASTEXITCODE) {throw 'Desktop editor keyboard/save/cancel regression failed; inspect tests.log'}
    [ordered]@{scope='Production editor header in a Win32 desktop XAML island; SDK projection and Windows XAML controls. Separate from the packaged TestHost and shipping WinUI framework binaries.';compilerSha256=$lock.tools.compiler.sha256;editorSha256=(Get-FileHash (Join-Path $repo 'tools/native-terminal-app/overlay/TerminalApp/ConnectorSavedCommandsEditor.h')).Hash;testSha256=(Get-FileHash "$PSScriptRoot/TerminalSavedCommandsEditor/DesktopEditor.cpp").Hash;passed=4} |
        ConvertTo-Json | Set-Content (Join-Path $evidence 'result.json') -Encoding utf8NoBOM
} finally { $env:PATH=$previousPath }
