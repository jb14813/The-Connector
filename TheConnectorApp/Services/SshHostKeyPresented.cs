namespace TheConnectorApp.Services;

internal sealed record SshHostKeyPresented(
    string KeyType,
    string Base64Key,
    string FingerprintSha256,
    string? FingerprintMd5)
{
    // FingerprintSha256 stores the OpenSSH-compatible body only:
    // base64 without SHA256: prefix and without trailing "=" padding.
    public string KnownHostsKeyPart => $"{KeyType} {Base64Key}";
}
