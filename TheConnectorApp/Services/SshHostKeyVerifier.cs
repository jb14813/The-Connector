namespace TheConnectorApp.Services;

internal enum SshHostKeyPromptKind
{
    Unknown,
    Changed
}

internal enum SshHostKeyPromptDecision
{
    Reject,
    Accept
}

internal sealed record SshHostKeyPromptRequest(
    SshHostKeyPromptKind Kind,
    SshHostKeyIdentity Identity,
    SshHostKeyPresented PresentedKey,
    IReadOnlyList<SshKnownHostEntry> ExistingEntries);

internal sealed record SshHostKeyVerifyResult(
    bool Trusted,
    SshHostKeyPromptKind? PromptKind);

internal interface ISshHostKeyVerifier
{
    bool HasKnownHostEntry(SshHostKeyIdentity identity);

    SshHostKeyVerifyResult Verify(
        SshHostKeyIdentity identity,
        SshHostKeyPresented presentedKey,
        bool allowPrompt);

    SshHostKeyVerifyResult VerifyAll(
        SshHostKeyIdentity identity,
        IReadOnlyList<SshHostKeyPresented> presentedKeys,
        bool allowPrompt);
}

internal sealed class SshHostKeyVerifier : ISshHostKeyVerifier
{
    private readonly SshKnownHostsStore _store;
    private readonly Func<SshHostKeyPromptRequest, SshHostKeyPromptDecision> _prompt;

    public SshHostKeyVerifier(
        SshKnownHostsStore store,
        Func<SshHostKeyPromptRequest, SshHostKeyPromptDecision> prompt)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
    }

    public bool HasKnownHostEntry(SshHostKeyIdentity identity)
    {
        return _store.Find(identity.KnownHostName).Count > 0;
    }

    public SshHostKeyVerifyResult Verify(
        SshHostKeyIdentity identity,
        SshHostKeyPresented presentedKey,
        bool allowPrompt)
    {
        return VerifyAll(identity, new[] { presentedKey }, allowPrompt);
    }

    public SshHostKeyVerifyResult VerifyAll(
        SshHostKeyIdentity identity,
        IReadOnlyList<SshHostKeyPresented> presentedKeys,
        bool allowPrompt)
    {
        var existingEntries = _store.Find(identity.KnownHostName);
        var keys = presentedKeys
            .Where(key => !string.IsNullOrWhiteSpace(key.KeyType) && !string.IsNullOrWhiteSpace(key.Base64Key))
            .DistinctBy(key => (key.KeyType, key.Base64Key))
            .ToArray();

        if (keys.Length == 0)
        {
            NetLog.Warn(NetLogCategory.Ssh, null, "hostkey.missing", fields: BuildFields(identity, null, null));
            return new SshHostKeyVerifyResult(false, null);
        }

        var revokedKey = keys.FirstOrDefault(key =>
            existingEntries.Any(entry => entry.IsRevoked && KeysMatch(entry, key)));
        if (revokedKey is not null)
        {
            NetLog.Warn(
                NetLogCategory.Ssh,
                null,
                "hostkey.revoked",
                fields: BuildFields(identity, revokedKey, null));
            return new SshHostKeyVerifyResult(false, null);
        }

        if (keys.All(key => existingEntries.Any(entry => KeysMatch(entry, key))))
        {
            NetLog.Info(NetLogCategory.Ssh, null, "hostkey.match", fields: BuildFields(identity, SelectPromptKey(keys), null));
            return new SshHostKeyVerifyResult(true, null);
        }

        var kind = existingEntries.Count == 0
            ? SshHostKeyPromptKind.Unknown
            : SshHostKeyPromptKind.Changed;
        var promptKey = SelectPromptKey(keys);

        NetLog.Warn(
            NetLogCategory.Ssh,
            null,
            kind == SshHostKeyPromptKind.Unknown ? "hostkey.unknown" : "hostkey.changed",
            fields: BuildFields(identity, promptKey, kind));

        if (!allowPrompt)
        {
            NetLog.Warn(NetLogCategory.Ssh, null, "hostkey.rejected", fields: BuildFields(identity, promptKey, kind));
            return new SshHostKeyVerifyResult(false, kind);
        }

        var request = new SshHostKeyPromptRequest(kind, identity, promptKey, existingEntries);
        if (_prompt(request) != SshHostKeyPromptDecision.Accept)
        {
            NetLog.Warn(NetLogCategory.Ssh, null, "hostkey.rejected", fields: BuildFields(identity, promptKey, kind));
            return new SshHostKeyVerifyResult(false, kind);
        }

        try
        {
            _store.ReplaceAll(identity, keys, DateTimeOffset.UtcNow);
            NetLog.Info(NetLogCategory.Ssh, null, "hostkey.accepted", fields: BuildFields(identity, promptKey, kind));
            return new SshHostKeyVerifyResult(true, kind);
        }
        catch (Exception ex)
        {
            NetLog.Error(
                NetLogCategory.Ssh,
                null,
                "hostkey.update.fail",
                "SSH host-key update failed.",
                ex,
                BuildFields(identity, promptKey, kind));
            return new SshHostKeyVerifyResult(false, kind);
        }
    }

    private static bool KeysMatch(SshKnownHostEntry entry, SshHostKeyPresented presentedKey)
    {
        return string.Equals(entry.KeyType, presentedKey.KeyType, StringComparison.Ordinal)
            && string.Equals(entry.Base64Key, presentedKey.Base64Key, StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, object?> BuildFields(
        SshHostKeyIdentity identity,
        SshHostKeyPresented? presentedKey,
        SshHostKeyPromptKind? kind)
    {
        var fields = new Dictionary<string, object?>
        {
            ["host"] = identity.NetworkHost,
            ["port"] = identity.NetworkPort,
            ["known_host"] = identity.KnownHostName,
        };

        if (presentedKey is not null)
        {
            fields["key_type"] = presentedKey.KeyType;
            fields["fingerprint_sha256"] = presentedKey.FingerprintSha256;
        }

        if (kind is not null)
        {
            fields["prompt_kind"] = kind.Value.ToString().ToLowerInvariant();
        }

        return fields;
    }

    private static SshHostKeyPresented SelectPromptKey(IReadOnlyList<SshHostKeyPresented> keys)
    {
        return keys
            .OrderBy(key => PromptRank(key.KeyType))
            .First();
    }

    private static int PromptRank(string keyType)
    {
        if (string.Equals(keyType, "ssh-ed25519", StringComparison.Ordinal)) return 0;
        if (keyType.StartsWith("ecdsa-", StringComparison.Ordinal)) return 1;
        if (keyType.Contains("rsa", StringComparison.Ordinal)) return 2;
        return 3;
    }
}
