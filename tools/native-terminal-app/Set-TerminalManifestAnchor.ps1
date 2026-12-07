[CmdletBinding()]
param([Parameter(Mandatory)][string]$PublishRoot, [Parameter(Mandatory)][string]$Manifest)
$ErrorActionPreference = 'Stop'
if (-not ('ConnectorPublishAnchor' -as [type])) {
    $reader = Get-Content -LiteralPath "$PSScriptRoot/../../TheConnectorApp/NativeShell/Companion/TerminalManifestAnchor.cs" -Raw
    $writer = @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TheConnectorApp.NativeShell.Companion;
public static class ConnectorPublishAnchor {
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr BeginUpdateResourceW(string path, bool deleteExisting);
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool UpdateResourceW(IntPtr handle, IntPtr type, string name, ushort language, byte[] data, uint size);
    [DllImport("kernel32", SetLastError=true)] static extern bool EndUpdateResourceW(IntPtr handle, bool discard);
    static void RejectReparse(string path) {
        for(var p=Path.GetFullPath(path); p!=null; p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) throw new IOException("Reparse publish input rejected.");
    }
    public static void Write(string root, string manifest) {
        var exe=Path.Combine(Path.GetFullPath(root),"TheConnector.exe");
        RejectReparse(exe); RejectReparse(manifest);
        // Reject any certificate table, including invalid/stale signatures: anchor BEFORE signing.
        using(var stream=File.Open(exe,FileMode.Open,FileAccess.Read,FileShare.Read)) {
            using(var r=new BinaryReader(stream)) {
                if(r.ReadUInt16()!=0x5a4d) throw new InvalidDataException("Not an apphost PE.");
                stream.Position=0x3c; int offset=r.ReadInt32(); stream.Position=offset;
                if(r.ReadUInt32()!=0x4550) throw new InvalidDataException("Not an apphost PE.");
                stream.Position=offset+24; var magic=r.ReadUInt16();
                if(magic!=0x20b) throw new InvalidDataException("Expected x64 published apphost.");
                stream.Position=offset+24+112+32;
                if(r.ReadUInt64()!=0) throw new InvalidDataException("Apphost has a certificate table; publish -> anchor -> sign required.");
            }
        }
        using(var input=File.Open(manifest,FileMode.Open,FileAccess.Read,FileShare.Read)) {
            var digest=SHA256.HashData(input);
            var update=BeginUpdateResourceW(exe,false);
            if(update==IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            bool committed=false;
            try {
                if(!UpdateResourceW(update,(IntPtr)10,TerminalManifestAnchor.ResourceName,TerminalManifestAnchor.ResourceLanguage,digest,32)) throw new Win32Exception(Marshal.GetLastWin32Error());
                bool ok=EndUpdateResourceW(update,false); update=IntPtr.Zero;
                if(!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
                committed=true;
            } finally { if(!committed && update!=IntPtr.Zero) EndUpdateResourceW(update,true); }
            if(!CryptographicOperations.FixedTimeEquals(digest,TerminalManifestAnchor.ReadFromApphost(exe))) throw new InvalidDataException("Written anchor verification failed.");
        }
    }
}
'@
    $readerBody = $reader -replace '(?m)^using .+;\r?\n', '' -replace 'namespace TheConnectorApp.NativeShell.Companion;', 'namespace TheConnectorApp.NativeShell.Companion {'
    Add-Type -TypeDefinition ($writer + $readerBody + '}')
}
[ConnectorPublishAnchor]::Write($PublishRoot, (Resolve-Path -LiteralPath $Manifest).Path)
Write-Output 'Anchored final unsigned TheConnector.exe; sign and verify this exact artifact next.'
