namespace TheConnectorApp.Services;

internal sealed record SshKnownHostEntry(
    string HostPatternText,
    string KeyType,
    string Base64Key,
    string OriginalLine,
    bool IsRevoked = false)
{
    public static SshKnownHostEntry? TryParse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        var trimmed = line.Trim();
        if (trimmed.StartsWith("#", StringComparison.Ordinal)) return null;

        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var hostFieldIndex = 0;
        var isRevoked = false;
        if (parts[0].StartsWith("@", StringComparison.Ordinal))
        {
            if (!string.Equals(parts[0], "@revoked", StringComparison.Ordinal)) return null;
            hostFieldIndex = 1;
            isRevoked = true;
        }

        if (parts.Length < hostFieldIndex + 3) return null;

        return new SshKnownHostEntry(
            parts[hostFieldIndex],
            parts[hostFieldIndex + 1],
            parts[hostFieldIndex + 2],
            line,
            isRevoked);
    }

    public bool MatchesPlainHost(string host)
    {
        return MatchesHost(host, matchPositiveWildcards: IsRevoked);
    }

    public bool MatchesHostForRemoval(string host)
    {
        return MatchesHost(host, matchPositiveWildcards: true);
    }

    private bool MatchesHost(string host, bool matchPositiveWildcards)
    {
        var matched = false;
        foreach (var pattern in HostPatternText.Split(
                     ',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (pattern.StartsWith("|", StringComparison.Ordinal)) continue;
            if (pattern.StartsWith("!", StringComparison.Ordinal))
            {
                if (MatchesHostPattern(pattern[1..], host)) return false;
                continue;
            }

            // Keep the app-owned plaintext fast path conservative. Wildcard
            // positive trust matches remain delegated to ssh-keygen when
            // available. Revocation and removal matching opt in to OpenSSH
            // wildcard semantics, and every negation must always honor them.
            if (matchPositiveWildcards
                    ? MatchesHostPattern(pattern, host)
                    : string.Equals(pattern, host, StringComparison.OrdinalIgnoreCase))
            {
                matched = true;
            }
        }

        return matched;
    }

    private static bool MatchesHostPattern(string pattern, string host)
    {
        var patternIndex = 0;
        var hostIndex = 0;
        var starIndex = -1;
        var starHostIndex = -1;

        while (hostIndex < host.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?'
                    || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(host[hostIndex])))
            {
                patternIndex++;
                hostIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                starHostIndex = hostIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                hostIndex = ++starHostIndex;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*') patternIndex++;
        return patternIndex == pattern.Length;
    }
}
