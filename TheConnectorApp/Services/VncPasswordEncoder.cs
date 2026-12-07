using System.Security.Cryptography;

namespace TheConnectorApp.Services;

/// <summary>
/// Encodes a VNC password using the standard VNC DES obfuscation.
/// Compatible with TightVNC, UltraVNC, RealVNC, Spookfish.
/// The password is padded/truncated to 8 bytes, then encrypted with
/// a well-known fixed DES key in ECB mode. Output is 16 hex chars.
/// </summary>
internal static class VncPasswordEncoder
{
    // VNC fixed key (bit-reversed for standard DES)
    private static readonly byte[] FixedKey = { 0xE8, 0x4A, 0xD6, 0x60, 0xC4, 0x72, 0x1A, 0xE0 };

    public static string Encode(string plainPassword)
    {
        var data = new byte[8];
        var plain = System.Text.Encoding.ASCII.GetBytes(plainPassword);
        var len = Math.Min(plain.Length, 8);
        Array.Copy(plain, data, len);

#pragma warning disable CA5351, CA5358 // Required by the standard VNC password-file wire format; this is obfuscation, not encryption at rest.
        using var des = DES.Create();
        des.Mode = CipherMode.ECB;
#pragma warning restore CA5351, CA5358
        des.Padding = PaddingMode.None;
        des.Key = FixedKey;

        using var encryptor = des.CreateEncryptor();
        var cipher = encryptor.TransformFinalBlock(data, 0, 8);

        return Convert.ToHexString(cipher).ToLowerInvariant();
    }
}
