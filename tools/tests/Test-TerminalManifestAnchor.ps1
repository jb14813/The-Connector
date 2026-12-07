[CmdletBinding()]
param([string]$Apphost = "$PSScriptRoot/../../TheConnectorApp/bin/Release/net9.0-windows/win-x64/TheConnector.exe")
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class AnchorFixtureResources {
  delegate bool TypeCallback(IntPtr m, IntPtr t, IntPtr p);
  delegate bool NameCallback(IntPtr m, IntPtr t, IntPtr n, IntPtr p);
  delegate bool LangCallback(IntPtr m, IntPtr t, IntPtr n, ushort l, IntPtr p);
  [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr LoadLibraryExW(string p, IntPtr f, uint flags);
  [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr m);
  [DllImport("kernel32", SetLastError=true)] static extern bool EnumResourceTypesW(IntPtr m, TypeCallback c, IntPtr p);
  [DllImport("kernel32", SetLastError=true)] static extern bool EnumResourceNamesW(IntPtr m, IntPtr t, NameCallback c, IntPtr p);
  [DllImport("kernel32", SetLastError=true)] static extern bool EnumResourceLanguagesW(IntPtr m, IntPtr t, IntPtr n, LangCallback c, IntPtr p);
  [DllImport("kernel32", SetLastError=true)] static extern IntPtr FindResourceExW(IntPtr m, IntPtr t, IntPtr n, ushort l);
  [DllImport("kernel32")] static extern uint SizeofResource(IntPtr m, IntPtr r);
  [DllImport("kernel32")] static extern IntPtr LoadResource(IntPtr m, IntPtr r);
  [DllImport("kernel32")] static extern IntPtr LockResource(IntPtr r);
  [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr BeginUpdateResourceW(string p, bool delete);
  [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool UpdateResourceW(IntPtr h, IntPtr t, string n, ushort l, byte[] data, uint size);
  [DllImport("kernel32", SetLastError=true)] static extern bool EndUpdateResourceW(IntPtr h, bool discard);
  public static void CorruptAnchor(string path, int length, ushort language) {
    var h=BeginUpdateResourceW(path,false); if(h==IntPtr.Zero) throw new Win32Exception();
    if(!UpdateResourceW(h,(IntPtr)10,"THECONNECTOR_TERMINAL_MANIFEST_SHA256",language,new byte[length],(uint)length)) {EndUpdateResourceW(h,true); throw new Win32Exception();}
    if(!EndUpdateResourceW(h,false)) throw new Win32Exception();
  }
  static string Key(IntPtr p) => p.ToInt64() <= 65535 ? "#"+p.ToInt64() : Marshal.PtrToStringUni(p);
  public static Dictionary<string,byte[]> Read(string path) {
    var m=LoadLibraryExW(path,IntPtr.Zero,0x22); if(m==IntPtr.Zero) throw new Win32Exception();
    var all=new Dictionary<string,byte[]>();
    try {
      TypeCallback tc=(a,t,p)=> { NameCallback nc=(b,u,n,q)=> { LangCallback lc=(c,v,o,l,s)=> {
        var r=FindResourceExW(m,t,n,l); var data=new byte[SizeofResource(m,r)];
        Marshal.Copy(LockResource(LoadResource(m,r)),data,0,data.Length); all.Add(Key(t)+"/"+Key(n)+"/"+l,data); return true;
      }; if(!EnumResourceLanguagesW(m,t,n,lc,IntPtr.Zero)) throw new Win32Exception(); return true;
      }; if(!EnumResourceNamesW(m,t,nc,IntPtr.Zero)) throw new Win32Exception(); return true;
      }; if(!EnumResourceTypesW(m,tc,IntPtr.Zero)) throw new Win32Exception(); return all;
    } finally {FreeLibrary(m);}
  }
}
'@
$fixtureRoot = Join-Path $PSScriptRoot '../../artifacts/task3-anchor'
New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null
$fixtureRoot = (Resolve-Path -LiteralPath $fixtureRoot).Path
$target = Join-Path $fixtureRoot 'TheConnector.exe'
Copy-Item -LiteralPath $Apphost -Destination $target -Force
$manifest = Join-Path $fixtureRoot 'runtime-manifest.json'
[IO.File]::WriteAllText($manifest, '{"fixture":1}', [Text.UTF8Encoding]::new($false))
$before = [AnchorFixtureResources]::Read($target)
if (-not ($before.Keys | Where-Object { $_.StartsWith('#16/') })) { throw 'Fixture has no version resource' }
if (-not ($before.Keys | Where-Object { $_.StartsWith('#14/') })) { throw 'Fixture has no icon group' }
if (-not ($before.Keys | Where-Object { $_.StartsWith('#24/') })) { throw 'Fixture has no manifest resource' }
& "$PSScriptRoot/../native-terminal-app/Set-TerminalManifestAnchor.ps1" -PublishRoot $fixtureRoot -Manifest $manifest
$after = [AnchorFixtureResources]::Read($target)
$key = '#10/THECONNECTOR_TERMINAL_MANIFEST_SHA256/0'
if (-not $after.ContainsKey($key)) { throw 'ASSERT: final EXE is missing its native manifest anchor' }
if ([Convert]::ToHexString($after[$key]) -cne (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash) { throw 'ASSERT: wrong manifest digest' }
foreach ($entry in $before.GetEnumerator()) {
    if ([Convert]::ToHexString($after[$entry.Key]) -cne [Convert]::ToHexString($entry.Value)) { throw "ASSERT: changed original resource $($entry.Key)" }
}
if ($after.Count -ne $before.Count + 1) { throw 'ASSERT: extra resource mutation' }
& "$PSScriptRoot/../native-terminal-app/Set-TerminalManifestAnchor.ps1" -PublishRoot $fixtureRoot -Manifest $manifest
if (([AnchorFixtureResources]::Read($target)).Count -ne $after.Count) { throw 'ASSERT: non-idempotent anchor' }
[IO.File]::WriteAllText($manifest, '{"fixture":2}', [Text.UTF8Encoding]::new($false))
& "$PSScriptRoot/../native-terminal-app/Set-TerminalManifestAnchor.ps1" -PublishRoot $fixtureRoot -Manifest $manifest
if ([Convert]::ToHexString(([AnchorFixtureResources]::Read($target))[$key]) -cne (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash) { throw 'ASSERT: stale anchor after changed inventory' }
"PASS: native anchor digest, all $($before.Count) original resources preserved, repeat and changed inventory."
$read = [ConnectorPublishAnchor].Assembly.GetType('TheConnectorApp.NativeShell.Companion.TerminalManifestAnchor').GetMethod('ReadFromApphost', [Reflection.BindingFlags]'Static,NonPublic')
function Assert-AnchorRejected {
    $rejected = $false
    try { $null = $read.Invoke($null, [object[]]@([string]$target)) }
    catch { if ($_.Exception.ToString() -notmatch 'InvalidDataException') { throw }; $rejected = $true }
    if (-not $rejected) { throw 'ASSERT: production reader accepted invalid anchor' }
}
[AnchorFixtureResources]::CorruptAnchor($target,31,0)
Assert-AnchorRejected
Copy-Item -LiteralPath $Apphost -Destination $target -Force
Assert-AnchorRejected
& "$PSScriptRoot/../native-terminal-app/Set-TerminalManifestAnchor.ps1" -PublishRoot $fixtureRoot -Manifest $manifest
[AnchorFixtureResources]::CorruptAnchor($target,32,1033)
Assert-AnchorRejected
Copy-Item -LiteralPath $Apphost -Destination $target -Force
$bytes = [IO.File]::ReadAllBytes($target)
$pe = [BitConverter]::ToInt32($bytes,0x3c)
[BitConverter]::GetBytes([uint32]256).CopyTo($bytes,$pe+24+112+32)
[BitConverter]::GetBytes([uint32]32).CopyTo($bytes,$pe+24+112+36)
[IO.File]::WriteAllBytes($target,$bytes)
$beforeRejectedWrite = (Get-FileHash -LiteralPath $target).Hash
$rejected = $false
try { & "$PSScriptRoot/../native-terminal-app/Set-TerminalManifestAnchor.ps1" -PublishRoot $fixtureRoot -Manifest $manifest }
catch { if ($_.Exception.ToString() -notmatch 'certificate table') { throw }; $rejected = $true }
if (-not $rejected -or (Get-FileHash -LiteralPath $target).Hash -cne $beforeRejectedWrite) { throw 'ASSERT: certificate-bearing apphost was modified' }
'PASS: production reader rejects missing/31-byte/duplicate-language anchors; tool refuses certificate table without mutation.'
