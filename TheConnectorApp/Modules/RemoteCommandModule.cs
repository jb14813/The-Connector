using TheConnectorApp;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

internal enum RemoteCommandKind
{
    CcsRestart,
    SfcsRestart,
    Shutdown,
    Restart,
}

/// <summary>
/// Wraps remote command execution with a busy guard.
/// Delegates to RemoteCommandService for actual SSH command execution.
/// </summary>
internal sealed class RemoteCommandModule
{
    private readonly IRemoteCommandService _remoteCmd;
    private RemoteCommandKind? _runningCommand;

    public RemoteCommandModule(IRemoteCommandService remoteCmd)
    {
        _remoteCmd = remoteCmd ?? throw new ArgumentNullException(nameof(remoteCmd));
    }

    public bool IsRunning => _runningCommand is not null;
    public RemoteCommandKind? RunningCommand => _runningCommand;

    public event Action? CommandStarted;
    public event Action? CommandCompleted;

    /// <summary>Raised when a command fails. Args: (message, title, isError). Form1 shows MessageBox.</summary>
    public event Action<string, string, bool>? MessageRequested;

    /// <summary>Run a sudo command on the main SSH connection.</summary>
    /// <remarks>Shutdown and restart treat transport loss as expected success because
    /// the remote machine can drop SSH before returning the command result.</remarks>
    public async Task<bool> RunMainCommandAsync(RemoteCommandKind kind,
        string password, string command, string failMessage, string failTitle)
    {
        if (_runningCommand is not null) return false;
        _runningCommand = kind;
        CommandStarted?.Invoke();
        bool expectDisconnect = kind is RemoteCommandKind.Shutdown or RemoteCommandKind.Restart;

        try
        {
            var (success, error) = await _remoteCmd.RunMainSudoCommandAsync(password, command);
            if (!success)
            {
                // Shutdown/reboot commands cause the remote to drop the SSH connection,
                // which surfaces as a command failure. Treat as expected success.
                if (expectDisconnect && IsTransportError(error))
                    return true;
                MessageRequested?.Invoke($"{failMessage}: {error}", failTitle, true);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (expectDisconnect && IsTransportError(ex.Message))
                return true; // remote powered off — expected
            AssistantLogger.Error("Remote command failed", ex);
            MessageRequested?.Invoke($"Command failed unexpectedly: {ex.Message}", "Error", true);
            return false;
        }
        finally
        {
            _runningCommand = null;
            CommandCompleted?.Invoke();
        }
    }

    /// <summary>Run a command on the CCS host via SSH tunnel.</summary>
    public async Task<bool> RunCcsCommandAsync(
        string ccsUser, string ccsPass, string command,
        string failMessage, string failTitle, uint ccsSftpPort, bool useSudo = true)
    {
        if (_runningCommand is not null) return false;
        _runningCommand = RemoteCommandKind.CcsRestart;
        CommandStarted?.Invoke();

        try
        {
            var (success, error) = await _remoteCmd.RunCcsSudoCommandAsync(
                ccsUser, ccsPass, command, (int)ccsSftpPort, useSudo);
            if (!success)
            {
                MessageRequested?.Invoke($"{failMessage}: {error}", failTitle, true);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Remote command failed", ex);
            MessageRequested?.Invoke($"Command failed unexpectedly: {ex.Message}", "Error", true);
            return false;
        }
        finally
        {
            _runningCommand = null;
            CommandCompleted?.Invoke();
        }
    }

    private static bool IsTransportError(string error) =>
        error.Contains("connection", StringComparison.OrdinalIgnoreCase)
        || error.Contains("socket", StringComparison.OrdinalIgnoreCase)
        || error.Contains("disposed", StringComparison.OrdinalIgnoreCase)
        || error.Contains("reset", StringComparison.OrdinalIgnoreCase);
}
