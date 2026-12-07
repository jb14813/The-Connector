using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;

namespace TheConnectorApp;

internal sealed partial class ConnectionContext
{
    private readonly ICcsShellSessionSource _ccsShellSource;
    private readonly IShellSessionSource _mainShellSource;
    private ShellCompanionHost? _ccsShellCompanion;
    internal ShellSessionOwner CcsShellSessions { get; }
    internal ShellCompanionHost CcsShellCompanion
    {
        get
        {
            lock (_shellCompanionGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _ccsShellCompanion ??= new(this, CcsShellSessions, new TerminalCompanionLauncher(), isCcs: true);
            }
        }
    }

    public async Task LaunchCcsShell(string username, string password)
    {
        try
        {
            if (await PrepareCcsShellAsync(username, password))
                await CcsShellCompanion.PresentAsync(CancellationToken.None);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception)
        {
            MessageRequested?.Invoke("CCS Shell Launch Failed",
                "The CCS Shell could not be opened. Verify the connection and installed terminal runtime.", MessageSeverity.Error);
        }
    }

    internal async Task<bool> PrepareCcsShellAsync(string username, string password)
    {
        var main = ShellSessions.GetSnapshot();
        var ports = CurrentTunnelPorts;
        if (_disposed || !main.Available || ports is null) return false;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, _sshModule.SessionToken);
        var result = await _ccsShellSource.ConnectAsync(BuildCcsSftpHostKeyIdentity(ports), username, password, cancellation.Token);

        // Stable loopback ports survive reconnects. A matching port alone cannot
        // authorize a late login after disconnect, recovery, or tail replacement.
        var current = ShellSessions.GetSnapshot();
        if (_disposed || !current.Available || main.Generation != current.Generation ||
            main.InvalidationRevision != current.InvalidationRevision || ports != CurrentTunnelPorts)
            return false;
        if (!result.Success)
        {
            MessageRequested?.Invoke("CCS Shell Launch Failed", result.Error ?? "CCS connection failed.", MessageSeverity.Error);
            return false;
        }
        CcsShellSessions.NotifyTransportAvailable();
        return CcsShellSessions.IsAvailable;
    }

    private void InvalidateShellSessions()
    {
        ShellSessions.Invalidate();
        _ccsShellSource.Invalidate();
    }
}
