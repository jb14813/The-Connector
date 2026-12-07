namespace TheConnectorApp.Services;

internal enum ExecutableTrustStatus
{
    Trusted,
    Missing,
    CurrentApplicationUnsigned,
    ChildSignatureInvalid,
    SignerMismatch,
}

internal readonly record struct ExecutableSignerInfo(bool HasValidSignature, string? Subject);

internal static class ExecutableTrustVerifier
{
    internal static ExecutableTrustStatus VerifyTrustedAppChildExecutable(string executablePath)
    {
        var currentExePath = Environment.ProcessPath ?? Application.ExecutablePath;
        return VerifyTrustedAppChildExecutable(
            executablePath,
            currentExePath,
            File.Exists,
            ReadSignerInfo);
    }

    internal static ExecutableTrustStatus VerifyTrustedAppChildExecutable(
        string executablePath,
        string currentExePath,
        Func<string, bool> fileExists,
        Func<string, ExecutableSignerInfo> readSigner)
    {
        var fullPath = Path.GetFullPath(executablePath);
        if (!fileExists(fullPath))
            return ExecutableTrustStatus.Missing;

        // A sidecar's length and last-write time can be preserved across a
        // replacement, so they are not a safe cache key for a trust decision.
        // Revalidate the signature and signer immediately before every launch.
        return EvaluateTrustedChildExecutable(
            currentExePath,
            fullPath,
            fileExists,
            readSigner);
    }

    internal static void EnsureTrustedAppChildExecutable(string executablePath, string displayName)
    {
        var status = VerifyTrustedAppChildExecutable(executablePath);
        switch (status)
        {
            case ExecutableTrustStatus.Trusted:
                return;
            case ExecutableTrustStatus.CurrentApplicationUnsigned:
                // 2026-06-02: fail closed. Previously an unsigned host (e.g. a
                // local dev build) skipped the signer check and launched the
                // child unverified. The shipped TheConnector and fzconnector
                // executables are signed with the same EV cert, so
                // this only blocks unsigned local builds — which must not
                // silently bypass the sidecar trust gate.
                throw new InvalidOperationException(
                    $"{displayName} signer verification failed: {DescribeFailure(status)}");
            case ExecutableTrustStatus.Missing:
                throw new FileNotFoundException($"{displayName} not found at: {executablePath}", executablePath);
            default:
                throw new InvalidOperationException($"{displayName} signer verification failed: {DescribeFailure(status)}");
        }
    }

    internal static ExecutableTrustStatus EvaluateTrustedChildExecutable(
        string currentExePath,
        string childExePath,
        Func<string, bool> fileExists,
        Func<string, ExecutableSignerInfo> readSigner)
    {
        if (!fileExists(childExePath))
            return ExecutableTrustStatus.Missing;

        var current = readSigner(currentExePath);
        if (!current.HasValidSignature || string.IsNullOrWhiteSpace(current.Subject))
            return ExecutableTrustStatus.CurrentApplicationUnsigned;

        var child = readSigner(childExePath);
        if (!child.HasValidSignature || string.IsNullOrWhiteSpace(child.Subject))
            return ExecutableTrustStatus.ChildSignatureInvalid;

        return string.Equals(current.Subject, child.Subject, StringComparison.OrdinalIgnoreCase)
            ? ExecutableTrustStatus.Trusted
            : ExecutableTrustStatus.SignerMismatch;
    }

    internal static ExecutableTrustStatus EvaluateTrustedAppChildExecutable(
        string currentExePath, string childExePath)
        => EvaluateTrustedChildExecutable(currentExePath, childExePath,
            File.Exists, ReadSignerInfo);

    private static ExecutableSignerInfo ReadSignerInfo(string path)
    {
        if (!UpdateChecker.HasValidAuthenticodeSignature(path))
            return new ExecutableSignerInfo(false, null);

        return UpdateChecker.TryGetSignerSubject(path, out var subject)
            ? new ExecutableSignerInfo(true, subject)
            : new ExecutableSignerInfo(false, null);
    }

    internal static string DescribeFailure(ExecutableTrustStatus status) => status switch
    {
        ExecutableTrustStatus.ChildSignatureInvalid => "child executable is unsigned or its signature is invalid",
        ExecutableTrustStatus.SignerMismatch => "child executable signer does not match the current app signer",
        ExecutableTrustStatus.CurrentApplicationUnsigned => "current app executable is unsigned",
        _ => status.ToString(),
    };
}
