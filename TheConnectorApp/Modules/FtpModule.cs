using TheConnectorApp;
using TheConnectorApp.Modules.Ipc;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// Orchestrates FTP/SFTP launch for the active tab. Every path opens custom
/// FileZilla via <see cref="IpcFtpHost"/> and drives SFTP (Renci) or FTP
/// (FluentFTP) in-process over a named pipe — no command-line credentials,
/// no external client fallbacks.
/// </summary>
internal sealed class FtpModule
{
    private IFtpSshContext? _sshModule;
    private Func<TunnelPorts?>? _getPortsFn;
    private Func<string, string, (string, string)?>? _sessionProvider;
    private Func<IFtpIpcHost>? _getIpcHostFn;
    private Func<string?>? _getDeviceNameFn;

    public void RegisterSshModule(IFtpSshContext sshModule)
    {
        _sshModule = sshModule ?? throw new ArgumentNullException(nameof(sshModule));
    }

    /// <summary>Register a ports accessor so FtpModule can read tunnel ports from ConnectionContext.</summary>
    public void RegisterPortsSource(Func<TunnelPorts?> getPortsFn)
    {
        _getPortsFn = getPortsFn ?? throw new ArgumentNullException(nameof(getPortsFn));
    }

    /// <summary>Register an IPC host accessor so FtpModule can reach the per-tab IpcFtpHost.</summary>
    public void RegisterIpcHostProvider(Func<IFtpIpcHost> getIpcHostFn)
    {
        _getIpcHostFn = getIpcHostFn ?? throw new ArgumentNullException(nameof(getIpcHostFn));
    }

    /// <summary>Register a tail-name accessor so FtpModule can label the IPC session.</summary>
    public void RegisterDeviceNameProvider(Func<string?> getDeviceNameFn)
    {
        _getDeviceNameFn = getDeviceNameFn ?? throw new ArgumentNullException(nameof(getDeviceNameFn));
    }

    /// <summary>
    /// Register the session-credential provider for the CCS FTP-ALG fallback.
    /// When CCS SFTP is not reachable and FTP is, the IPC pipeline uses the
    /// per-session (user, pass) tokens minted by <c>FtpAlgEndpoint.PrepareSession</c>
    /// instead of the user's real CCS password.
    /// </summary>
    public void RegisterSessionProvider(Func<string, string, (string, string)?> provider)
    {
        _sessionProvider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    /// <summary>Raised when a user-facing message needs to be shown. Args: (message, title, isError).</summary>
    public event Action<string, string, bool>? MessageRequested;

    /// <summary>Raised exactly once per launch attempt. (success, errorMessage).</summary>
    public event Action<bool, string?>? LaunchCompleted;

    // -----------------------------------------------------------------------
    // Main FTP (direct SFTP to device:22 with the user's stored password)
    // -----------------------------------------------------------------------

    public async Task LaunchMainFtpAsync(
        string targetIp, string user, string password,
        string? ftpLocalPath, bool ensureTailFolder, bool createDailyFolders,
        string tail)
    {
        bool success = false;
        string? error = null;
        try
        {
            var localDir = ResolveMainLocalDir(ftpLocalPath, ensureTailFolder, createDailyFolders, tail, out error);
            if (error is not null) return;

            var host = _getIpcHostFn?.Invoke();
            if (host is null)
            {
                error = "IPC host not registered";
                MessageRequested?.Invoke("Internal error: IPC host not registered.", "FTP Launch Failed", true);
                return;
            }

            var deviceName = _getDeviceNameFn?.Invoke() ?? tail;
            var identity = SshHostKeyIdentity.ForEndpoint(targetIp, 22, deviceName);
            var (ok, err) = await host.LaunchMainAsync(
                targetIp: targetIp,
                user: user,
                password: password,
                deviceName: deviceName,
                localDir: localDir,
                hostKeyIdentity: identity,
                ct: _sshModule?.SessionToken ?? CancellationToken.None);

            if (!ok)
            {
                error = err ?? "Launch failed";
                MessageRequested?.Invoke(error, "FTP Launch Failed", true);
                return;
            }
            success = true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            NetLog.Error(NetLogCategory.Ftp, _sshModule?.TabSlug, "launch.main.fail",
                "LaunchMainFtpAsync threw", ex);
            MessageRequested?.Invoke(ex.Message, "FTP Launch Failed", true);
        }
        finally
        {
            LaunchCompleted?.Invoke(success, error);
        }
    }

    private string ResolveMainLocalDir(
        string? ftpLocalPath, bool ensureTailFolder, bool createDailyFolders, string tail,
        out string? error)
    {
        error = null;

        var basePath = FtpLauncher.GetLocalPathIfExists(ftpLocalPath, "FTP", out var ftpWarning);
        if (ftpWarning != null)
        {
            MessageRequested?.Invoke(ftpWarning, "FTP Local Folder Missing", false);
        }

        var pathAutomation = ensureTailFolder || createDailyFolders;
        bool basePathSet = !string.IsNullOrWhiteSpace(ftpLocalPath);

        string? prepared = null;
        if (!string.IsNullOrWhiteSpace(basePath))
        {
            prepared = FtpLauncher.PrepareFtpLocalPathForTail(
                basePath, tail, ensureTailFolder, createDailyFolders, out var ftpPrepError);
            if (ftpPrepError != null)
            {
                MessageRequested?.Invoke(ftpPrepError, "FTP Local Folder Error", true);
            }
        }

        if (pathAutomation && string.IsNullOrWhiteSpace(prepared))
        {
            if (!basePathSet)
            {
                MessageRequested?.Invoke(
                    "Set a Default Log path in FTP Setup to auto-create tail/day folders. Launching with the user profile this time.",
                    "FTP Local Folder Not Set", false);
            }
            else
            {
                error = "Path automation enabled but local folder preparation failed.";
                return string.Empty;
            }
        }
        else if (!pathAutomation && !basePathSet)
        {
            MessageRequested?.Invoke(
                "Set a Default Log path in FTP Setup to reuse a local folder. Launching with the user profile this time.",
                "FTP Local Folder Not Set", false);
        }

        return prepared ?? basePath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    // -----------------------------------------------------------------------
    // CCS FTP: try SFTP over the loopback tunnel (CcsSftpPort, real CCS creds).
    // If SFTP isn't reachable, fall back to FTP over CcsFtpPort using per-session
    // tokens minted by FtpAlgEndpoint.PrepareSession.
    // -----------------------------------------------------------------------

    public async Task LaunchCcsFtpAsync(string ccsUser, string ccsPass, string? ccsFtpLocalPath)
    {
        bool success = false;
        string? error = null;
        try
        {
            var sshConnected = _sshModule?.IsConnected ?? false;
            var ccsSftpAvailable = _sshModule?.CcsSftpAvailable ?? false;
            var ccsFtpAvailableCached = _sshModule?.CcsFtpAvailable ?? false;
            var tunnelPorts = _getPortsFn?.Invoke();

            if (!sshConnected || tunnelPorts is null)
            {
                NetLog.Warn(NetLogCategory.Ftp, _sshModule?.TabSlug, "ccs.abort.no_ssh",
                    "CCS-FTP aborted: SSH not connected");
                error = "SSH not connected.";
                MessageRequested?.Invoke(
                    "Start a connection first (Ping -> Connect) before opening CCS-FTP.",
                    "Connection Required", false);
                return;
            }

            var sftpOk = ccsSftpAvailable
                || await _sshModule!.ProbeCcsSftpAsync(tunnelPorts.CcsSftpPort, 3000);
            _sshModule!.SetCcsSftpAvailable(sftpOk);

            (string SessionUser, string SessionPass)? ftpSession = null;
            if (!sftpOk)
            {
                var ftpOk = ccsFtpAvailableCached
                    || await _sshModule!.ProbeCcsFtpAsync(tunnelPorts.CcsFtpPort, 3000);
                _sshModule!.SetCcsFtpAvailable(ftpOk);
                if (!ftpOk)
                {
                    NetLog.Warn(NetLogCategory.Ftp, _sshModule?.TabSlug, "ccs.abort.unreachable",
                        "CCS-FTP aborted: neither SFTP nor FTP reachable");
                    error = "CCS FTP/SFTP not reachable.";
                    MessageRequested?.Invoke(
                        "CCS FTP/SFTP is not reachable through the tunnel right now.",
                        "CCS Unreachable", true);
                    return;
                }

                ftpSession = _sessionProvider?.Invoke(ccsUser, ccsPass);
                if (ftpSession is null)
                {
                    NetLog.Warn(NetLogCategory.Ftp, _sshModule?.TabSlug, "ccs.abort.no_alg_session",
                        "CCS-FTP aborted: FTP-ALG endpoint not ready for session credentials");
                    error = "FTP endpoint not ready.";
                    MessageRequested?.Invoke(
                        "FTP endpoint not ready — try again in a moment.",
                        "FTP Session Error", true);
                    return;
                }
            }

            var localDir = FtpLauncher.GetLocalPathIfExists(ccsFtpLocalPath, "CCS FTP", out var ccsFtpWarning)
                           ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (ccsFtpWarning != null)
            {
                MessageRequested?.Invoke(ccsFtpWarning, "FTP Local Folder Missing", false);
            }

            var host = _getIpcHostFn?.Invoke();
            if (host is null)
            {
                error = "IPC host not registered";
                MessageRequested?.Invoke("Internal error: IPC host not registered.", "CCS-FTP Launch Failed", true);
                return;
            }

            var deviceName = _getDeviceNameFn?.Invoke() ?? "CCS";
            var ccsIdentity = sftpOk
                ? SshHostKeyIdentity.ForCcsTunnel(
                    "127.0.0.1",
                    checked((int)tunnelPorts.CcsSftpPort),
                    _sshModule?.TabSlug,
                    deviceName)
                : null;

            if (sftpOk && ccsIdentity is not null)
            {
                var trusted = await _sshModule!.EnsureCcsHostKeyTrustedAsync(
                    ccsUser,
                    ccsPass,
                    tunnelPorts.CcsSftpPort,
                    ccsIdentity,
                    "ccs-ftp");
                if (!trusted.Success)
                {
                    error = string.IsNullOrWhiteSpace(trusted.Error)
                        ? "SSH host key was not trusted."
                        : trusted.Error;
                    MessageRequested?.Invoke(error, "CCS-FTP Launch Failed", true);
                    return;
                }
            }

            var (ok, err) = await host.LaunchCcsAsync(
                sftpAvailable: sftpOk,
                loopbackSftpPort: tunnelPorts.CcsSftpPort,
                loopbackFtpPort: tunnelPorts.CcsFtpPort,
                ccsUser: ccsUser,
                ccsPass: ccsPass,
                ftpSession: ftpSession,
                deviceName: deviceName,
                localDir: localDir,
                ccsSftpHostKeyIdentity: ccsIdentity,
                ct: _sshModule?.SessionToken ?? CancellationToken.None);

            if (!ok)
            {
                error = err ?? "Launch failed";
                MessageRequested?.Invoke(error, "CCS-FTP Launch Failed", true);
                return;
            }
            success = true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            NetLog.Error(NetLogCategory.Ftp, _sshModule?.TabSlug, "launch.ccs.fail",
                "LaunchCcsFtpAsync threw", ex);
            MessageRequested?.Invoke(ex.Message, "CCS-FTP Launch Failed", true);
        }
        finally
        {
            LaunchCompleted?.Invoke(success, error);
        }
    }
}
