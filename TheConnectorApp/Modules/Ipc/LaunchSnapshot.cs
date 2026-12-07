using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Immutable snapshot of the parameters captured when an IpcSession is first
/// launched. Used by the supervisor (IpcSession.ReconnectAsync) to rebuild the
/// correct ITransferClient after an SSH transport drop, without going back
/// through launch-time decisions (SFTP-vs-FTP probe, ALG session-token minting).
///
/// For CCS-FTP sessions, User/Password carry the already-minted FTP-ALG session
/// tokens from FtpAlgEndpoint.PrepareSession — NOT the user's SSH credentials.
/// That's the correct value to re-use on reconnect: the ALG endpoint accepts
/// the same tokens for the lifetime of the session.
/// </summary>
internal sealed record LaunchSnapshot(
    TransferProtocol Protocol,
    string SessionTag,
    string Host,
    int Port,
    string User,
    string Password,
    string DeviceName,
    string LocalDir,
    string RemoteDir,
    SshHostKeyIdentity? HostKeyIdentity);
