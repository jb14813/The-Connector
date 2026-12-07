using System.Collections.Generic;
using FluentFTP;
using FluentFTP.Exceptions;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// <see cref="ITransferClient"/> backed by FluentFTP's <see cref="FtpClient"/>.
/// Used by the IPC pipeline for the CCS FTP-ALG fallback path when CCS SFTP
/// is not reachable. Credentials are the per-session FTP-ALG tokens minted by
/// <c>FtpAlgEndpoint.PrepareSession</c>, not the user's real CCS password.
/// </summary>
internal sealed class FtpTransferClient : ITransferClient
{
    private readonly FtpClient _client;
    private readonly string _logTag;
    private int _disposed;

    // Test seams. Production defaults are wired in the constructor below to
    // forward straight to the real FluentFTP client. Tests reach in via
    // [InternalsVisibleTo("TheConnectorApp.Tests")] and substitute these to
    // simulate transfer outcomes and listing/stat responses without needing a
    // live FTP server.
    // Mirrors the SshModule._pingFunc seam pattern used elsewhere in the app.
    //
    // FluentFTP 52.1.0 split the return-type story between the two methods:
    // DownloadStream returns bool (true == file downloaded, false == failed),
    // while UploadStream returns FtpStatus (Success / Failed / Skipped). We
    // keep the seam signatures faithful to the underlying API so production
    // defaults are a one-line passthrough and tests speak the same vocabulary.
    internal Func<Stream, string, long, Action<FtpProgress>?, bool> _downloadStreamFunc;
    internal Func<Stream, string, FtpRemoteExists, bool, Action<FtpProgress>?, FtpStatus> _uploadStreamFunc;
    internal Func<string, bool, bool> _createDirectoryFunc;
    internal Func<string, FtpListItem[]> _getListingFunc;
    internal Func<string, FtpListItem?> _getObjectInfoFunc;

    public FtpTransferClient(string host, int port, string user, string password, string logTag = "ftp")
    {
        _logTag = logTag;
        _client = new FtpClient(host, user, password, port)
        {
            Config =
            {
                // The tunnel is loopback; TLS is not useful here and adds a cert-trust
                // headache we don't need for localhost.
                EncryptionMode = FtpEncryptionMode.None,
                DataConnectionType = FtpDataConnectionType.PASV,
                ConnectTimeout = 20_000,
                ReadTimeout = 30_000,
                // Send a NOOP every 30s to stop the remote FTP-ALG (or any NAT on
                // the path) from tearing down an idle control connection. Same role
                // as SSH keepalive on the SFTP side.
                NoopInterval = 30_000,
            }
        };

        // Default seams: forward to the real FluentFTP client. Tests overwrite
        // these fields after construction to inject canned transfer and metadata
        // results.
        _downloadStreamFunc = (stream, remotePath, resumeFrom, cb) =>
            _client.DownloadStream(stream, remotePath, resumeFrom, cb);
        _uploadStreamFunc = (stream, remotePath, exists, createDir, cb) =>
            _client.UploadStream(stream, remotePath, exists, createDir, cb);
        _createDirectoryFunc = (remotePath, force) =>
            _client.CreateDirectory(remotePath, force);
        _getListingFunc = path => _client.GetListing(path);
        _getObjectInfoFunc = remotePath => _client.GetObjectInfo(remotePath);

        // Pipe every FluentFTP wire-level message into AssistantLogger so we can
        // see exactly what the FTP-ALG endpoint said when a connect fails. Each
        // session gets its own log tag so parallel device tabs are readable.
        _client.LegacyLogger = (level, message) =>
        {
            try
            {
                // Route FluentFTP's wire-level trace into the traffic stream.
                // This fires on every FTP command/response pair (EPSV, RETR,
                // STOR, ...) — it's the per-frame detail, not lifecycle.
                switch (level)
                {
                    case FtpTraceLevel.Error:
                        NetLog.TrafficError(NetLogCategory.Ftp, _logTag, "wire.error",
                            new FtpException(message));
                        break;
                    case FtpTraceLevel.Warn:
                        NetLog.Warn(NetLogCategory.Ftp, _logTag, "wire.warn", message);
                        break;
                    default:
                        NetLog.Traffic(NetLogCategory.Ftp, _logTag, "wire",
                            new Dictionary<string, object?> { ["msg"] = message });
                        break;
                }
            }
            catch { }
        };
    }

    public bool IsConnected => _client.IsConnected;

    public void Connect() => _client.Connect();

    public void Disconnect()
    {
        try { if (_client.IsConnected) _client.Disconnect(); } catch { }
    }

    public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var items = _getListingFunc(path);
        var result = new List<TransferFileInfo>(items.Length);
        foreach (var i in items)
        {
            ct.ThrowIfCancellationRequested();
            if (i.Name == "." || i.Name == "..") continue;

            bool isDir = i.Type == FtpObjectType.Directory;
            result.Add(new TransferFileInfo(
                Name: i.Name,
                Size: i.Size,
                IsDirectory: isDir,
                LastWriteTimeUtc: i.Modified.Kind == DateTimeKind.Utc ? i.Modified : i.Modified.ToUniversalTime(),
                // RawPermissions is the unix-style perm string for UNIX-format listings;
                // for DOS-format or MLSD listings it's empty — leave as null in that case.
                PermissionsText: string.IsNullOrEmpty(i.RawPermissions) ? null : i.RawPermissions,
                Owner: CombineOwner(i.RawOwner, i.RawGroup)));
        }
        return result;
    }

    public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var info = _getObjectInfoFunc(remotePath);
            if (info is null) return null;
            var mtime = info.Modified.Kind == DateTimeKind.Utc ? info.Modified : info.Modified.ToUniversalTime();
            return (info.Size, mtime);
        }
        catch (FtpException)
        {
            return null;
        }
    }

    public void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        Action<FtpProgress> cb = p =>
        {
            ct.ThrowIfCancellationRequested();
            onProgress(p.TransferredBytes);
        };
        // FluentFTP's restartPosition issues a REST command to the server before
        // the RETR, so the server starts from the offset we pass. The stream is
        // written to from the caller's current position, which the worker has
        // already sought to resumeFrom (keeping the local/remote offsets aligned).
        //
        // FluentFTP's DownloadStream returns bool — true means the bytes were
        // transferred end-to-end. false collapses both "server rejected the
        // RETR" (permissions, file vanished mid-transfer) and "FluentFTP
        // skipped the transfer" cases. Either way TransferWorker would emit
        // TransferDoneFrame(success: true) on absence-of-exception, so we
        // surface the failure as an IOException so the worker treats it as a
        // failed transfer instead of silently reporting completion with zero
        // bytes written.
        bool ok;
        try
        {
            ok = _downloadStreamFunc(stream, remotePath, resumeFrom, cb);
            // Cancellation can arrive after FluentFTP's final progress callback
            // but before the synchronous transfer call returns.
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        if (!ok)
            throw new IOException($"FTP download did not complete (status=Failed, remote='{remotePath}')");
    }

    public void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        Action<FtpProgress> cb = p =>
        {
            ct.ThrowIfCancellationRequested();
            onProgress(resumeFrom + p.TransferredBytes);
        };
        FtpRemoteExists exists;
        if (resumeFrom > 0)
            exists = FtpRemoteExists.Resume;
        else if (canOverride)
            exists = FtpRemoteExists.Overwrite;
        else
            exists = FtpRemoteExists.Skip;
        // FluentFTP returns FtpStatus from UploadStream — Success means the bytes
        // were transferred. Failed means the server rejected the STOR. Skipped
        // means FluentFTP saw the remote file already exists with FtpRemoteExists.Skip
        // — but TransferWorker only reaches this code path after its own
        // file_exists prompt. Rename deliberately uses canOverride=false so a
        // second collision at the chosen remote name is not overwritten. In
        // that case Skipped must surface as a failure, not be reported as a
        // successful transfer.
        FtpStatus status;
        try
        {
            status = _uploadStreamFunc(stream, remotePath, exists, false, cb);
            // Preserve a cancellation that wins at the completion boundary,
            // after FluentFTP has stopped reporting progress.
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        if (status != FtpStatus.Success)
            throw new IOException($"FTP upload did not complete (status={status}, remote='{remotePath}')");
    }

    public void DeleteFile(string remotePath)      => _client.DeleteFile(remotePath);
    public void DeleteDirectory(string remotePath) => _client.DeleteDirectory(remotePath);
    public void CreateDirectory(string remotePath)
    {
        bool ok = _createDirectoryFunc(remotePath, false);
        if (!ok)
            throw new IOException($"FTP mkdir did not complete (remote='{remotePath}')");
    }

    public void EnsureDirectory(string remotePath)
    {
        _createDirectoryFunc(remotePath, true);
    }

    public void Rename(string fromFullPath, string toFullPath) => _client.Rename(fromFullPath, toFullPath);

    public void ChangePermissions(string remotePath, short octalMode)
    {
        // FluentFTP's Chmod takes the numeric octal as an int literal — e.g. 755 means 0755.
        // Not all FTP servers implement SITE CHMOD; FluentFTP will throw if unsupported,
        // which we let propagate up to the worker's per-op try/catch.
        _client.Chmod(remotePath, octalMode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Disconnect();
        try { _client.Dispose(); } catch { }
    }

    private static string? CombineOwner(string? owner, string? group)
    {
        if (string.IsNullOrEmpty(owner) && string.IsNullOrEmpty(group)) return null;
        return $"{owner ?? ""} {group ?? ""}".Trim();
    }
}
