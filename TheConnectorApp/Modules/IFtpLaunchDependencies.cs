using TheConnectorApp.Modules.Ipc;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

internal interface IFtpSshContext
{
    bool IsConnected { get; }
    bool CcsSftpAvailable { get; }
    bool CcsFtpAvailable { get; }
    CancellationToken SessionToken { get; }
    string? TabSlug { get; }

    Task<bool> ProbeCcsSftpAsync(uint port, int timeoutMs);
    Task<bool> ProbeCcsFtpAsync(uint port, int timeoutMs);
    void SetCcsSftpAvailable(bool value);
    void SetCcsFtpAvailable(bool value);
    Task<(bool Success, string Error)> EnsureCcsHostKeyTrustedAsync(
        string ccsUser,
        string ccsPass,
        uint ccsSftpPort,
        SshHostKeyIdentity identity,
        string source,
        TimeSpan? timeout = null);
}

internal interface IFtpIpcHost
{
    Task<(bool Success, string? Error)> LaunchMainAsync(
        string targetIp,
        string user,
        string password,
        string deviceName,
        string localDir,
        SshHostKeyIdentity? hostKeyIdentity = null,
        CancellationToken ct = default);

    Task<(bool Success, string? Error)> LaunchCcsAsync(
        bool sftpAvailable,
        uint loopbackSftpPort,
        uint loopbackFtpPort,
        string ccsUser,
        string ccsPass,
        (string SessionUser, string SessionPass)? ftpSession,
        string deviceName,
        string localDir,
        SshHostKeyIdentity? ccsSftpHostKeyIdentity = null,
        CancellationToken ct = default);
}
