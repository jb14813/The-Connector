[CmdletBinding()]
param([string]$NativeSourceRoot)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (-not $NativeSourceRoot) { $NativeSourceRoot = Join-Path $root 'artifacts/wt790' }
$NativeSourceRoot = [IO.Path]::GetFullPath($NativeSourceRoot)
$lock = Get-Content (Join-Path $root 'tools/native-terminal-app/source.lock.json') -Raw | ConvertFrom-Json
$compiler = $lock.tools.compiler
if ((Get-FileHash -LiteralPath $compiler.path).Hash -cne $compiler.sha256) { throw 'Native test compiler differs from source lock' }
$vc = [IO.Path]::GetFullPath((Join-Path (Split-Path $compiler.path -Parent) '../../..'))
$sdk = 'C:/Program Files (x86)/Windows Kits/10'
$sdkVersion = $lock.windowsTargetPlatformVersion
$jsonRoot = Join-Path $NativeSourceRoot 'obj/x64/vcpkg/x64-windows-static'
$jsonLibrary = Join-Path $jsonRoot 'lib/jsoncpp.lib'
if (-not (Test-Path -LiteralPath $jsonLibrary)) { throw "Build the locked native dependency tree first; missing $jsonLibrary" }
$out = Join-Path $root 'artifacts/saved-command-tests'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$compileArgs = @('/nologo', '/EHsc', '/std:c++17', '/utf-8', '/W4', '/WX', '/MT', '/DNOMINMAX', '/DUNICODE', '/D_UNICODE',
    "/I$vc/include", "/I$sdk/Include/$sdkVersion/ucrt", "/I$sdk/Include/$sdkVersion/shared", "/I$sdk/Include/$sdkVersion/um",
    "/I$jsonRoot/include", "/I$root/tools/native-terminal-app/overlay/TerminalApp", "$PSScriptRoot/native/ConnectorSavedCommandsTests.cpp",
    "/Fo$out/", "/Fe$out/ConnectorSavedCommandsTests.exe", '/link', "/LIBPATH:$vc/lib/x64",
    "/LIBPATH:$sdk/Lib/$sdkVersion/ucrt/x64", "/LIBPATH:$sdk/Lib/$sdkVersion/um/x64", $jsonLibrary, 'kernel32.lib')
& $compiler.path @compileArgs 2>&1 | Tee-Object -FilePath (Join-Path $out 'build.log')
if ($LASTEXITCODE -ne 0) { throw 'Saved-command native test compilation failed' }
& (Join-Path $out 'ConnectorSavedCommandsTests.exe') $out 2>&1 | Tee-Object -FilePath (Join-Path $out 'tests.log')
if ($LASTEXITCODE -ne 0) { throw 'Saved-command native tests failed' }
