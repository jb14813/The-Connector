using System.Security.Cryptography.X509Certificates;
using System.Security;
using System.Security.Cryptography;

namespace TheConnectorApp.NativeShell.Companion;

internal static class TerminalTrustValidation
{
    internal static void RequireSameLeaf(X509Certificate2 expected, X509Certificate2 actual)
    {
        if (!CryptographicOperations.FixedTimeEquals(expected.RawData, actual.RawData))
            throw new SecurityException("Terminal signer certificate mismatch.");
    }

    internal static void RequireManifestDigest(ReadOnlySpan<byte> anchor, ReadOnlySpan<byte> manifest)
    {
        if (anchor.Length != 32 || !CryptographicOperations.FixedTimeEquals(anchor, SHA256.HashData(manifest)))
            throw new SecurityException("Terminal manifest does not match the signed apphost anchor.");
    }

    internal static void RequireFileHash(Stream file, long length, string expectedHash)
    {
        if (length < 0 || file.Length != length || expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
            throw new SecurityException("Invalid terminal file identity.");
        file.Position = 0;
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(expectedHash)))
            throw new SecurityException("Terminal file hash mismatch.");
        file.Position = 0;
    }
}
