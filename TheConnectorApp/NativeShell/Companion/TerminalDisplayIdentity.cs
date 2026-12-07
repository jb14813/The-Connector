using System.Globalization;
using System.Text;

namespace TheConnectorApp.NativeShell.Companion;

// An immutable display snapshot only: never consulted for launch/session authority.
internal static class TerminalDisplayIdentity
{
    internal static string Encode(string? tail, string? ip)
    {
        var caption = $"Shell — {Sanitize(tail, 80)} ({Sanitize(ip, 64)})";
        var encoded = new StringBuilder(caption.Length * 4);
        foreach (var unit in caption) encoded.Append(((ushort)unit).ToString("X4", CultureInfo.InvariantCulture));
        return encoded.ToString();
    }

    private static string Sanitize(string? input, int limit)
    {
        // Keep only a bounded prefix, but process enough scalar units to decide
        // whether ellipsis is needed. Leading/trailing spaces do not use credit.
        var text = new StringBuilder(limit + 2);
        var pendingSpace = false;
        foreach (var scalar in (input ?? string.Empty).EnumerateRunes())
        {
            var value = scalar.Value;
            var space = value is <= 0x1f or >= 0x7f and <= 0x9f or 0x61c or
                >= 0x200b and <= 0x200f or >= 0x2028 and <= 0x202e or 0x2060 or
                >= 0x2066 and <= 0x2069 or 0xfeff or 0x20;
            if (space) { pendingSpace = text.Length != 0; continue; }
            if (pendingSpace) text.Append(' ');
            pendingSpace = false;
            text.Append(scalar.ToString());
            if (text.Length > limit)
            {
                var end = limit - 1;
                if (char.IsHighSurrogate(text[end - 1])) --end;
                text.Length = end;
                text.Append('…');
                break;
            }
        }
        return text.Length == 0 ? "unknown" : text.ToString();
    }
}
