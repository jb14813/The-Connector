using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace TheConnectorApp.NativeShell.Companion;

// Also source-linked by the unsigned publish-resource tool: one resource identity.
internal static class TerminalManifestAnchor
{
    internal const string ResourceName = "THECONNECTOR_TERMINAL_MANIFEST_SHA256";
    internal const ushort ResourceLanguage = 0;
    internal const int DigestLength = 32;

    internal static byte[] ReadFromApphost(string path)
    {
        var module = LoadLibraryExW(path, IntPtr.Zero, 0x22); // data file + image resource, never execute
        if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int languages = 0;
            bool exactLanguage = true;
            LanguageCallback callback = (_, _, _, language, _) =>
            { languages++; exactLanguage &= language == ResourceLanguage; return true; };
            if (!EnumResourceLanguagesW(module, (IntPtr)10, ResourceName, callback, IntPtr.Zero) ||
                languages != 1 || !exactLanguage)
                throw new InvalidDataException("Missing or ambiguous terminal manifest anchor.");
            var resource = FindResourceExW(module, (IntPtr)10, ResourceName, ResourceLanguage);
            if (resource == IntPtr.Zero || SizeofResource(module, resource) != DigestLength)
                throw new InvalidDataException("Invalid terminal manifest anchor length.");
            var address = LockResource(LoadResource(module, resource));
            if (address == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            var digest = new byte[DigestLength];
            Marshal.Copy(address, digest, 0, digest.Length);
            return digest;
        }
        finally { FreeLibrary(module); }
    }

    private delegate bool LanguageCallback(IntPtr module, IntPtr type, IntPtr name, ushort language, IntPtr parameter);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool EnumResourceLanguagesW(IntPtr module, IntPtr type, string name, LanguageCallback callback, IntPtr parameter);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr FindResourceExW(IntPtr module, IntPtr type, string name, ushort language);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr resource);
}
