[CmdletBinding()]
param([string]$FixtureDllDirectory)
$ErrorActionPreference = 'Stop'
$lock = Get-Content "$PSScriptRoot/../native-terminal-app/source.lock.json" -Raw | ConvertFrom-Json
$compiler = $lock.tools.compiler
if ((Get-FileHash -LiteralPath $compiler.path).Hash -cne $compiler.sha256) { throw 'Fixture compiler differs from source lock' }
$vc = [IO.Path]::GetFullPath((Join-Path (Split-Path $compiler.path -Parent) '../../..'))
$sdk = "C:/Program Files (x86)/Windows Kits/10"
$sdkVersion = $lock.windowsTargetPlatformVersion
$out = Join-Path $PSScriptRoot '../../artifacts/task3-native-peer'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$out = (Resolve-Path -LiteralPath $out).Path
$wire = Join-Path $PSScriptRoot '../native-terminal-app/overlay/TerminalConnection'
$compileArgs = @('/nologo','/EHsc','/std:c++20','/utf-8','/W4','/MD','/DCONNECTOR_PIPE_STATIC',"/I$vc/include", "/I$sdk/Include/$sdkVersion/ucrt", "/I$sdk/Include/$sdkVersion/shared", "/I$sdk/Include/$sdkVersion/um", "/I$wire",
    "$PSScriptRoot/TerminalNativePeer/Peer.cpp", "$wire/ConnectorWire.cpp", "$wire/ConnectorPipeClient.cpp", "$wire/ConnectorPipeEndpoint.cpp", "/Fo$out/", "/Fe$out/expected.exe", '/link', "/LIBPATH:$vc/lib/x64", "/LIBPATH:$sdk/Lib/$sdkVersion/ucrt/x64", "/LIBPATH:$sdk/Lib/$sdkVersion/um/x64", 'kernel32.lib', 'bcrypt.lib')
if ($FixtureDllDirectory) {
    $out = (Resolve-Path -LiteralPath $FixtureDllDirectory).Path
    $compileArgs = @('/nologo','/EHsc','/std:c++20','/utf-8','/W4','/MT','/DCONNECTOR_PEER_DLL',"/I$vc/include", "/I$sdk/Include/$sdkVersion/ucrt", "/I$sdk/Include/$sdkVersion/shared", "/I$sdk/Include/$sdkVersion/um", "/I$wire",
        "$PSScriptRoot/TerminalNativePeer/Peer.cpp", "$wire/ConnectorWire.cpp", "/Fo$out/", "/Fe$out/expected.exe", '/link', "/LIBPATH:$vc/lib/x64", "/LIBPATH:$sdk/Lib/$sdkVersion/ucrt/x64", "/LIBPATH:$sdk/Lib/$sdkVersion/um/x64", "$out/TerminalConnection.lib", '/NODEFAULTLIB:libucrt.lib','ucrt.lib','kernel32.lib', 'bcrypt.lib')
}
$compileArgs += 'user32.lib'
& $compiler.path @compileArgs 2>&1 | Tee-Object -FilePath "$out/build.log"
if ($LASTEXITCODE -ne 0) { throw 'Native fixture compile failed' }
[IO.File]::WriteAllText("$out/expected.exe.sha256", (Get-FileHash "$out/expected.exe").Hash)
"Native fixture: $out/expected.exe; exact locked compiler $($compiler.path)"
