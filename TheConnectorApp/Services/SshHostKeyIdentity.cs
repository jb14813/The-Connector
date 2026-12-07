namespace TheConnectorApp.Services;

internal sealed record SshHostKeyIdentity(
    string NetworkHost,
    int NetworkPort,
    string KnownHostName,
    string DisplayName)
{
    public static SshHostKeyIdentity ForEndpoint(string host, int port, string? displayName)
    {
        var knownHost = port == 22 ? host : $"[{host}]:{port}";
        return new SshHostKeyIdentity(
            host,
            port,
            knownHost,
            string.IsNullOrWhiteSpace(displayName) ? host : displayName);
    }

    public static SshHostKeyIdentity ForCcsTunnel(string host, int port, string? tabSlug, string? tail)
    {
        var safeSlug = string.IsNullOrWhiteSpace(tabSlug) ? "unknown" : tabSlug;
        var alias = $"theconnector-ccs-{safeSlug}";
        var display = string.IsNullOrWhiteSpace(tail) ? "CCS" : $"{tail} CCS";
        return new SshHostKeyIdentity(host, port, alias, display);
    }
}
