namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Protocol-agnostic file transfer client used by <see cref="TransferWorker"/>.
/// Two concrete implementations exist: <see cref="SftpTransferClient"/> (wraps
/// Renci.SshNet's <c>SftpClient</c>) and <see cref="FtpTransferClient"/>
/// (wraps FluentFTP's <c>FtpClient</c>).
///
/// The worker drives all file operations through this interface so the same
/// pipe protocol serves both CCS SFTP (loopback tunnel, real CCS credentials)
/// and CCS FTP-ALG (loopback tunnel, per-session FTP-ALG tokens from
/// <c>FtpAlgEndpoint.PrepareSession</c>).
///
/// All methods are synchronous — the worker loop is a single dedicated
/// background task, so there's no benefit from async here and it keeps the
/// two backends aligned with their respective native sync APIs.
/// </summary>
internal interface ITransferClient : IDisposable
{
    /// <summary>Open the underlying connection. Throws on failure.</summary>
    void Connect();

    /// <summary>Close the underlying connection. Idempotent.</summary>
    void Disconnect();

    bool IsConnected { get; }

    /// <summary>
    /// List <paramref name="path"/>, excluding "." and "..". The worker passes
    /// the result straight to <see cref="ListEntry"/> records on the wire.
    /// </summary>
    IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct);

    /// <summary>
    /// Stat <paramref name="remotePath"/>. Returns null if the file does not exist.
    /// Used by the download/upload file-exists pre-flight.
    /// </summary>
    (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct);

    /// <summary>
    /// Download <paramref name="remotePath"/> into <paramref name="stream"/>.
    /// When <paramref name="resumeFrom"/> is > 0 the implementation resumes
    /// from that byte offset in the remote file (SFTP seeks the local stream,
    /// FTP issues a REST command via FluentFTP's restartPosition argument).
    /// Progress callback fires per chunk with total bytes transferred so far
    /// (NOT including the resume offset — the caller adds it if needed).
    /// Implementations throw <see cref="OperationCanceledException"/> from the
    /// progress callback when <paramref name="ct"/> cancels.
    /// </summary>
    void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct);

    /// <summary>
    /// Upload <paramref name="stream"/> to <paramref name="remotePath"/>.
    /// <paramref name="canOverride"/> allows overwriting an existing remote file.
    /// When <paramref name="resumeFrom"/> is &gt; 0, the implementation appends to the
    /// existing remote file starting from that byte offset (SFTP uses FileMode.Append,
    /// FTP uses FtpRemoteExists.Resume). The caller has already seeked the local stream
    /// past the resume offset.
    /// </summary>
    void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct);

    void DeleteFile(string remotePath);
    void DeleteDirectory(string remotePath);

    /// <summary>
    /// Create exactly <paramref name="remotePath"/> for an explicit FZ mkdir command.
    /// Implementations must throw if the requested directory was not created.
    /// </summary>
    void CreateDirectory(string remotePath);

    /// <summary>
    /// Ensure <paramref name="remotePath"/> exists for implicit upload parent setup.
    /// Existing directories are acceptable here; real backend errors still throw.
    /// </summary>
    void EnsureDirectory(string remotePath);

    void Rename(string fromFullPath, string toFullPath);

    /// <summary>
    /// Change POSIX permissions. FTP servers may not support this — implementations
    /// are allowed to no-op if the underlying protocol has no equivalent.
    /// </summary>
    void ChangePermissions(string remotePath, short octalMode);
}

/// <summary>
/// Protocol-neutral file metadata. Mapped to <see cref="ListEntry"/> by
/// <see cref="TransferWorker"/> before going on the wire.
/// </summary>
internal sealed record TransferFileInfo(
    string Name,
    long Size,
    bool IsDirectory,
    DateTime LastWriteTimeUtc,
    string? PermissionsText,
    string? Owner);
