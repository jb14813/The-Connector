using System.Security.Cryptography.X509Certificates;
using System.Security;
using System.Runtime.InteropServices;

namespace TheConnectorApp.NativeShell.Companion;

internal static class ShellAuthenticode
{
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;

    internal static X509Certificate2 ReadTrustedLeaf(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, info, false);
        var data = CreateVerificationRequest(info);
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        try
        {
            if (WinVerifyTrust(IntPtr.Zero, ref action, ref data) != 0) throw new SecurityException("Terminal Authenticode trust failed.");
            var provider = WTHelperProvDataFromStateData(data.State);
            if (provider == IntPtr.Zero) throw new SecurityException("Missing verified signature state.");
            var signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var certificate = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
            if (certificate == IntPtr.Zero) throw new SecurityException("Missing verified signer leaf.");
            var contextPointer = Marshal.PtrToStructure<ProviderCertificateHead>(certificate).Certificate;
            if (contextPointer == IntPtr.Zero) throw new SecurityException("Missing verified signer certificate.");
            var context = Marshal.PtrToStructure<CertificateContextHead>(contextPointer);
            if (context.Length is 0 or > 65536 || context.Encoded == IntPtr.Zero) throw new SecurityException("Invalid signer certificate.");
            var encoded = new byte[context.Length]; Marshal.Copy(context.Encoded, encoded, 0, encoded.Length);
            return X509CertificateLoader.LoadCertificate(encoded);
        }
        finally
        {
            data.StateAction = 2; WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            Marshal.DestroyStructure<TrustFile>(info); Marshal.FreeHGlobal(info);
        }
    }

    private static TrustData CreateVerificationRequest(IntPtr file) => new()
    {
        Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1,
        File = file, StateAction = 1, ProviderFlags = WTD_CACHE_ONLY_URL_RETRIEVAL // cache-only, no UI
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TrustFile { internal uint Size; [MarshalAs(UnmanagedType.LPWStr)] internal string Path; internal IntPtr Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustData { internal uint Size; internal IntPtr Policy, Sip; internal uint UiChoice, Revocation, UnionChoice; internal IntPtr File; internal uint StateAction; internal IntPtr State, Url; internal uint ProviderFlags, UiContext; internal IntPtr SignatureSettings; }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderCertificateHead { internal uint Size; internal IntPtr Certificate; }
    [StructLayout(LayoutKind.Sequential)] private struct CertificateContextHead { internal uint Encoding; internal IntPtr Encoded; internal uint Length; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, bool counterSigner, uint counterIndex);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
}
