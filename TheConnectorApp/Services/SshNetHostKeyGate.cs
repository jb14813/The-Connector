using Renci.SshNet.Common;

namespace TheConnectorApp.Services;

internal sealed class SshNetHostKeyGate
{
    private readonly ISshHostKeyVerifier _verifier;
    private readonly SshHostKeyIdentity _identity;
    private readonly NetLogCategory _category;
    private readonly string? _tabSlug;
    private readonly string _source;
    private SshHostKeyPresented? _pendingApproval;

    public SshNetHostKeyGate(
        ISshHostKeyVerifier verifier,
        SshHostKeyIdentity identity,
        NetLogCategory category,
        string? tabSlug,
        string source)
    {
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _category = category;
        _tabSlug = tabSlug;
        _source = string.IsNullOrWhiteSpace(source) ? "sshnet" : source;
    }

    public bool HasPendingApproval => _pendingApproval is not null;

    public void HandleHostKeyReceived(HostKeyEventArgs e)
    {
        try
        {
            e.CanTrust = Evaluate(FromHostKeyEventArgs(e));
        }
        catch (Exception ex)
        {
            NetLog.Error(_category, _tabSlug, "hostkey.verify.fail", "SSH.NET host-key verification failed.", ex);
            e.CanTrust = false;
        }
    }

    internal bool Evaluate(SshHostKeyPresented presentedKey)
    {
        var result = _verifier.Verify(_identity, presentedKey, allowPrompt: false);
        if (result.Trusted)
        {
            return true;
        }

        if (result.PromptKind is not null)
        {
            _pendingApproval = presentedKey;
            NetLog.Warn(_category, _tabSlug, "hostkey.approval.required",
                fields: BuildFields(presentedKey, result.PromptKind.Value));
        }

        return false;
    }

    public bool PromptForPendingApproval()
    {
        if (_pendingApproval is null)
        {
            return false;
        }

        var result = _verifier.Verify(_identity, _pendingApproval, allowPrompt: true);
        if (!result.Trusted)
        {
            return false;
        }

        _pendingApproval = null;
        return true;
    }

    private IReadOnlyDictionary<string, object?> BuildFields(
        SshHostKeyPresented presentedKey,
        SshHostKeyPromptKind kind)
    {
        return new Dictionary<string, object?>
        {
            ["source"] = _source,
            ["host"] = _identity.NetworkHost,
            ["port"] = _identity.NetworkPort,
            ["known_host"] = _identity.KnownHostName,
            ["key_type"] = presentedKey.KeyType,
            ["fingerprint_sha256"] = presentedKey.FingerprintSha256,
            ["prompt_kind"] = kind.ToString().ToLowerInvariant(),
        };
    }

    internal static SshHostKeyPresented FromHostKeyEventArgs(HostKeyEventArgs e)
    {
        return new SshHostKeyPresented(
            e.HostKeyName,
            Convert.ToBase64String(e.HostKey),
            NormalizeSha256Fingerprint(e.FingerPrintSHA256),
            e.FingerPrintMD5);
    }

    private static string NormalizeSha256Fingerprint(string fingerprint)
    {
        const string prefix = "SHA256:";
        var value = fingerprint.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? fingerprint[prefix.Length..]
            : fingerprint;
        return value.TrimEnd('=');
    }
}
