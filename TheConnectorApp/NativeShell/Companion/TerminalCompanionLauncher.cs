namespace TheConnectorApp.NativeShell.Companion;

internal sealed class TerminalCompanionLauncher
{
    internal async Task<ShellCompanionProcess> StartAsync(Guid contextId, Guid launchId, string? tail, string? targetIp, CancellationToken cancellationToken)
    {
        if (contextId == Guid.Empty || launchId == Guid.Empty) throw new ArgumentException("Empty terminal launch identity.");
        var displayToken = TerminalDisplayIdentity.Encode(tail, targetIp);
        var inputs = await Task.Run(() => new TerminalCompanionTrust().Verify(), cancellationToken).ConfigureAwait(false);
        try { return await ShellCompanionProcess.StartAsync(inputs, contextId, launchId, displayToken, cancellationToken).ConfigureAwait(false); }
        catch { inputs.Dispose(); throw; }
    }
}

internal sealed class TrustedCompanionInputs(string imagePath, string parentPath, TerminalFileGuards guards) : IDisposable
{
    internal string ImagePath { get; } = imagePath;
    internal string ParentPath { get; } = parentPath;
    public void Dispose() => guards.Dispose();
}
