using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace TheConnectorApp.Services;

/// <summary>
/// Deterministic 4-character slug identifying a connection tab in log records.
/// Derived from SHA1(tail + "|" + ip) so the same aircraft always gets the
/// same slug across sessions — makes cross-session log triage possible.
/// This is a stable identifier, not a cryptographic integrity or secrecy
/// primitive. Its output also participates in the CCS known-host alias, so the
/// algorithm must not change without an intentional trust-key migration.
///
/// The 4-hex space contains 65,536 values, so collisions are possible. A
/// collision conflates log labels and CCS host-key aliases; host-key validation
/// remains fail-closed, but the user may receive a key-change prompt that must
/// be reviewed rather than silently accepting a different key.
/// </summary>
internal static class TabSlug
{
    private static readonly ConcurrentDictionary<string, string> _cache = new();

    public static string For(string? tail, string? ip)
    {
        var key = (tail ?? string.Empty) + "|" + (ip ?? string.Empty);
        if (string.IsNullOrEmpty(key) || key == "|") return "----";

        return _cache.GetOrAdd(key, static k =>
        {
            var bytes = Encoding.UTF8.GetBytes(k);
#pragma warning disable CA5350 // Compatibility identifier only; not used for cryptographic security.
            var hash = SHA1.HashData(bytes);
#pragma warning restore CA5350
            // First 2 bytes → 4 hex chars. Lowercase for grep-friendliness.
            return hash[0].ToString("x2") + hash[1].ToString("x2");
        });
    }
}
