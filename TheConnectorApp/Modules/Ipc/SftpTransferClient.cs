using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Ipc;

// Narrow abstraction over the two SftpClient methods that CreateDirectoryCore
// needs. Production: RenciSftpBackend wraps the real Renci.SshNet.SftpClient.
// Tests: a fake implementation lets us drive each per-segment branch (fast-
// path skip, benign exists-race, file-blocks-path rethrow, real-error
// propagation) without standing up a live SFTP server. The contract is
// deliberately minimal — adding new methods would tempt callers to widen
// the abstraction beyond the directory-walk use-case.
internal interface ISftpBackend
{
    // Creates a single directory segment. Throws whatever Renci would throw —
    // SshException, SftpPermissionDeniedException, etc.
    void CreateDirectory(string path);

    // Checks whether `path` exists as a directory.
    //   Returns true with isDirectory=true  → path exists and is a directory.
    //   Returns true with isDirectory=false → path exists but is NOT a
    //                                          directory (a file is blocking
    //                                          the path).
    //   Returns false with isDirectory=false → path does not exist.
    // The bool/out-bool split lets the walker distinguish "skip mkdir, it's
    // already a directory" from "let mkdir run and surface the real error".
    bool TryGetIsDirectory(string path, out bool isDirectory);
}

internal sealed class SftpConnectionInfoOwner : IDisposable
{
    private AuthenticationMethod[]? _authenticationMethods;

    public SftpConnectionInfoOwner(
        ConnectionInfo connectionInfo,
        AuthenticationMethod[] authenticationMethods)
    {
        ConnectionInfo = connectionInfo;
        _authenticationMethods = authenticationMethods;
    }

    public ConnectionInfo ConnectionInfo { get; }

    public void Dispose()
    {
        var methods = Interlocked.Exchange(ref _authenticationMethods, null);
        if (methods is null) return;

        for (var i = methods.Length - 1; i >= 0; i--)
        {
            try { methods[i].Dispose(); } catch { }
        }
    }
}

/// <summary>
/// <see cref="ITransferClient"/> backed by Renci.SshNet's <see cref="SftpClient"/>.
/// Used by the IPC pipeline for main SSH and CCS SFTP paths.
/// </summary>
internal sealed class SftpTransferClient : ITransferClient
{
    private SftpClient _client;
    private SftpConnectionInfoOwner _connectionInfoOwner;
    private readonly ISshHostKeyVerifier? _hostKeyVerifier;
    private readonly SshHostKeyIdentity? _hostKeyIdentity;
    private readonly string _host;
    private readonly int _port;
    private readonly string _user;
    private readonly string _password;
    private SshNetHostKeyGate? _hostKeyGate;
    private int _disposed;

    // Narrow test seams around the transfer and listing calls. Production defaults
    // forward directly to the current SSH.NET client; tests replace them to
    // exercise mapping/resume/cancellation behavior without a live SFTP server.
    internal Func<string, IEnumerable<ISftpFile>> _listDirectoryFunc;
    internal Action<string, Stream, Action<ulong>?> _downloadFileAction;
    internal Action<Stream, string, bool, Action<ulong>?> _uploadFileAction;
    internal Func<string, Stream> _openReadFunc;
    internal Func<string, FileMode, FileAccess, Stream> _openWriteFunc;

    public SftpTransferClient(
        string host,
        int port,
        string user,
        string password,
        ISshHostKeyVerifier? hostKeyVerifier = null,
        SshHostKeyIdentity? hostKeyIdentity = null)
    {
        _hostKeyVerifier = hostKeyVerifier;
        _hostKeyIdentity = hostKeyIdentity;
        _host = host;
        _port = port;
        _user = user;
        _password = password;
        (_client, _connectionInfoOwner) = CreateClient();
        _listDirectoryFunc = path => _client.ListDirectory(path);
        _downloadFileAction = (path, stream, progress) =>
            _client.DownloadFile(path, stream, progress);
        _uploadFileAction = (stream, path, canOverride, progress) =>
            _client.UploadFile(stream, path, canOverride, progress);
        _openReadFunc = path => _client.OpenRead(path);
        _openWriteFunc = (path, mode, access) => _client.Open(path, mode, access);
    }

    // Renci's one-liner `new SftpClient(host, port, user, password)` builds a
    // PasswordConnectionInfo that offers ONLY PasswordAuthenticationMethod.

    // Some servers offer multiple authentication methods. This client offers
    // both password and keyboard-interactive so either supported path can work.
    //
    //
    // Carry BOTH password and keyboard-interactive. Renci tries them in order;
    // password-only servers accept on the first attempt, and keyboard-
    // interactive servers prompt "Password:" and our handler auto-fills with
    // the same password — no user-visible prompt. Mirrors the pattern in
    // SshConnectionManager.RunCommandOnPortAsync.
    internal static SftpConnectionInfoOwner CreateConnectionInfoOwner(
        string host, int port, string user, string password)
    {
        PasswordAuthenticationMethod? pwAuth = null;
        KeyboardInteractiveAuthenticationMethod? kiAuth = null;
        try
        {
            pwAuth = new PasswordAuthenticationMethod(user, password);
            kiAuth = new KeyboardInteractiveAuthenticationMethod(user);
            kiAuth.AuthenticationPrompt += (_, e) => FillPromptsWithPassword(e, password);
            // 30s auth-phase timeout matches SshConnectionManager's main SSH path.
            // Without this, a CCS device that half-accepts then stalls can hang
            // the SFTP launch indefinitely waiting for the auth banner.
            var connectionInfo = new ConnectionInfo(host, port, user, pwAuth, kiAuth)
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            var owner = new SftpConnectionInfoOwner(connectionInfo, [pwAuth, kiAuth]);
            pwAuth = null;
            kiAuth = null;
            return owner;
        }
        finally
        {
            try { kiAuth?.Dispose(); } catch { }
            try { pwAuth?.Dispose(); } catch { }
        }
    }

    // Kept as a named static method (not an inline lambda) so unit tests can
    // exercise the prompt-fill logic directly without having to raise Renci's
    // event via reflection.
    internal static void FillPromptsWithPassword(
        AuthenticationPromptEventArgs e, string password)
    {
        foreach (var p in e.Prompts)
            p.Response = password;
    }

    private (SftpClient Client, SftpConnectionInfoOwner ConnectionInfoOwner) CreateClient()
    {
        var connectionInfoOwner = CreateConnectionInfoOwner(_host, _port, _user, _password);
        SftpClient? client = null;
        try
        {
            client = new SftpClient(connectionInfoOwner.ConnectionInfo)
            {
                OperationTimeout = TimeSpan.FromSeconds(30),
                // Send keepalive@openssh.com every 30s so sshd's ClientAliveInterval
                // doesn't idle-drop us mid-session and NAT entries stay warm. Renci's
                // default is disabled; without this a device with a short server-side
                // idle window kills the SFTP session whenever the user steps away.
                KeepAliveInterval = TimeSpan.FromSeconds(30),
            };

            if (_hostKeyVerifier is not null && _hostKeyIdentity is not null)
            {
                var hostKeyGate = new SshNetHostKeyGate(
                    _hostKeyVerifier,
                    _hostKeyIdentity,
                    NetLogCategory.Ipc,
                    tabSlug: null,
                    source: "sftp");
                client.HostKeyReceived += (_, e) => hostKeyGate.HandleHostKeyReceived(e);
                _hostKeyGate = hostKeyGate;
            }
            else
            {
                _hostKeyGate = null;
            }

            return (client, connectionInfoOwner);
        }
        catch
        {
            try { client?.Dispose(); } catch { }
            connectionInfoOwner.Dispose();
            throw;
        }
    }

    public bool IsConnected => _client.IsConnected;

    public void Connect()
    {
        try
        {
            _client.Connect();
            return;
        }
        catch when (_hostKeyGate?.HasPendingApproval == true)
        {
            try { _client.Disconnect(); } catch { }
            DisposeClientResources();

            if (!_hostKeyGate.PromptForPendingApproval())
            {
                throw new InvalidOperationException("SSH host key was not trusted.");
            }

            NetLog.Info(NetLogCategory.Ipc, null, "sftp.retry.after_hostkey_accept",
                fields: new Dictionary<string, object?>
                {
                    ["host"] = _host,
                    ["port"] = _port,
                    ["known_host"] = _hostKeyIdentity?.KnownHostName,
                });

            (_client, _connectionInfoOwner) = CreateClient();
            _client.Connect();
        }
    }

    public void Disconnect()
    {
        try { if (_client.IsConnected) _client.Disconnect(); } catch { }
    }

    public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var entries = _listDirectoryFunc(path);
        ct.ThrowIfCancellationRequested();
        var result = new List<TransferFileInfo>(64);
        foreach (var f in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (f.Name == "." || f.Name == "..") continue;

            result.Add(new TransferFileInfo(
                Name: f.Name,
                Size: f.Length,
                IsDirectory: f.IsDirectory,
                LastWriteTimeUtc: f.LastWriteTimeUtc,
                PermissionsText: FormatPermissions(f),
                Owner: $"{f.UserId} {f.GroupId}"));
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var attr = _client.GetAttributes(remotePath);
            return (attr.Size, attr.LastWriteTimeUtc);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Renci's SftpClient.DownloadFile(path, stream) reads the remote file
        // starting at offset 0 and writes to the stream starting at the
        // stream's current position. To resume, seek the stream first and
        // use the overload that takes an explicit server offset. The
        // overload exists on SftpClient since 2020.x:
        //   DownloadFile(string path, Stream output, Action<ulong>? downloadCallback = null)
        // takes an offset via the stream position on the server side too —
        // actually it doesn't, so we read the range manually when resuming.
        //
        // For resumeFrom == 0 we use the fast path.
        if (resumeFrom <= 0)
        {
            // Renci invokes the progress callback on a ThreadPool thread — throwing
            // OCE from it kills the process (unhandled on the pool thread). The only
            // safe way to interrupt a Renci transfer from another thread is to close
            // the output stream, which makes Renci's next Write throw IOException on
            // the calling thread where our op handler's catch blocks can see it.
            using var reg = ct.Register(() => { try { stream.Close(); } catch { } });
            try
            {
                _downloadFileAction(remotePath, stream, bytes =>
                {
                    if (!ct.IsCancellationRequested)
                        onProgress((long)bytes);
                });
                // A cancellation can race with SSH.NET's final progress event,
                // after the last stream access. If the call returns normally,
                // still preserve the caller's cancellation outcome.
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            return;
        }

        // Resume path: open the remote file, seek to resumeFrom, and copy
        // into the stream chunk by chunk so we can drive the progress/cancel
        // checks ourselves.
        using var remote = _openReadFunc(remotePath);
        remote.Seek(resumeFrom, SeekOrigin.Begin);

        var buffer = new byte[64 * 1024];
        long copied = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            int n = remote.Read(buffer, 0, buffer.Length);
            if (n <= 0) break;

            stream.Write(buffer, 0, n);
            copied += n;
            onProgress(copied);
        }
        ct.ThrowIfCancellationRequested();
    }

    public void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Renci invokes the progress callback on a ThreadPool thread — throwing
        // OCE from it kills the process. Close the input stream on cancel so
        // Renci's next Read throws IOException on the calling thread.
        using var reg = ct.Register(() => { try { stream.Close(); } catch { } });
        try
        {
            if (resumeFrom > 0)
            {
                // Resume: open the remote file for writing and seek to the
                // negotiated resume offset, then copy the remaining bytes chunk
                // by chunk so we can drive progress + cancel ourselves.
                //
                // 2026-06-02: explicit Seek(resumeFrom) rather than
                // FileMode.Append. Append writes at the server's current EOF,
                // which only equals resumeFrom if the remote file hasn't changed
                // since its size was stat'd. If it grew (or another writer
                // touched it), Append lands the bytes at the wrong offset and
                // silently corrupts the file. The local stream is already seeked
                // to resumeFrom by the caller, so the remote must be written at
                // the same offset. Mirrors the download resume path above.
                using var remote = _openWriteFunc(remotePath, FileMode.OpenOrCreate, FileAccess.Write);
                if (remote.Length < resumeFrom)
                {
                    throw new IOException(
                        $"Cannot resume SFTP upload because the remote file is shorter " +
                        $"than the negotiated offset (remote='{remotePath}', " +
                        $"length={remote.Length}, resume={resumeFrom}).");
                }

                // If the remote grew after its size was negotiated, discard
                // that untrusted tail before copying the local remainder.
                if (remote.Length > resumeFrom)
                    remote.SetLength(resumeFrom);
                remote.Seek(resumeFrom, System.IO.SeekOrigin.Begin);
                var buffer = new byte[64 * 1024];
                long copied = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = stream.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;
                    remote.Write(buffer, 0, n);
                    copied += n;
                    onProgress(resumeFrom + copied);
                }
                ct.ThrowIfCancellationRequested();
                return;
            }

            _uploadFileAction(stream, remotePath, canOverride, bytes =>
            {
                if (!ct.IsCancellationRequested)
                    onProgress((long)bytes);
            });
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public void DeleteFile(string remotePath)   => _client.DeleteFile(remotePath);
    public void DeleteDirectory(string remotePath) => _client.DeleteDirectory(remotePath);

    public void CreateDirectory(string remotePath) =>
        CreateExactDirectoryCore(new RenciSftpBackend(_client), remotePath);

    internal static void CreateExactDirectoryCore(ISftpBackend backend, string remotePath)
    {
        try
        {
            backend.CreateDirectory(remotePath);
        }
        catch (SshException ex) when (ex is not SftpException && LooksLikeExistsRace(ex))
        {
            throw new IOException($"SFTP mkdir did not complete (remote='{remotePath}')", ex);
        }
    }

    /// <summary>
    /// Ensures a remote directory exists, including any missing parent directories.
    /// Renci's <c>SftpClient.CreateDirectory</c> fails if the parent doesn't
    /// exist, so we walk the path from root to leaf and create each level.
    /// Already-existing segments are silently skipped via the fast-path
    /// exists-check; real errors (permission-denied, transport faults,
    /// disk-full, file-blocks-path) propagate to the caller.
    /// </summary>
    public void EnsureDirectory(string remotePath) =>
        // Wrap the real Renci client in the ISftpBackend abstraction so the
        // walker logic is testable without standing up a live SFTP server.
        // Allocation per call is cheap; EnsureDirectory is invoked once per
        // upload's parent-tree creation, not on the hot per-byte path.
        CreateDirectoryCore(new RenciSftpBackend(_client), remotePath);

    // Per-segment walker extracted as a static so unit tests can drive it
    // through a fake ISftpBackend without instantiating the real SftpClient.
    // The behaviour split:
    //   1. Pre-check via TryGetIsDirectory: if the segment already exists as
    //      a directory, skip the mkdir call — saves a round-trip and avoids
    //      the "every catch SshException" pattern's false success on real
    //      errors like permission-denied.
    //   2. If pre-check missed, attempt the mkdir. Only "exists"-shaped
    //      SshExceptions (filtered via LooksLikeExistsRace) are even
    //      considered for swallow — anything else propagates immediately.
    //   3. After an exists-shaped exception, re-verify: if the path IS now
    //      a directory, the race-creator (typically FZ winning a concurrent
    //      mkdir) was benign and we swallow. If the path is NOT a directory
    //      (a regular file is blocking the path), rethrow the original
    //      exception so the caller sees the real failure shape rather than
    //      a confusing "no such directory" error downstream.
    internal static void CreateDirectoryCore(ISftpBackend backend, string remotePath)
    {
        // Split the POSIX path into segments and build up from the root.
        var segments = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = remotePath.StartsWith('/') ? "/" : "";
        foreach (var seg in segments)
        {
            current = current.Length == 0 || current == "/"
                ? current + seg
                : current + "/" + seg;

            // Fast-path: already a directory → skip mkdir entirely. The bool
            // out-parameter distinguishes "found and is directory" from
            // "found but is a file" (which we must NOT skip — let mkdir run,
            // surface the resulting "File exists" error, and rethrow it).
            if (backend.TryGetIsDirectory(current, out var isDir) && isDir) continue;

            try
            {
                backend.CreateDirectory(current);
            }
            catch (Renci.SshNet.Common.SshException ex) when (LooksLikeExistsRace(ex))
            {
                // Exists-shaped error AFTER our exists-check returned false.
                // Two explanations: (a) FZ won a race and created the directory
                // between our check and our mkdir (benign), or (b) a regular
                // file already occupies the path (NOT benign). Verify via
                // TryGetIsDirectory: if it's a directory now, the race-creator
                // was benign and we swallow. If it's a file (or fundamentally
                // not a directory), rethrow the ORIGINAL exception so the
                // caller sees the real failure shape.
                if (!(backend.TryGetIsDirectory(current, out var nowIsDir) && nowIsDir))
                    throw;
            }
            // All other SshException types (permission-denied, transport drops,
            // disk-full) propagate uncaught to the caller — TransferWorker's
            // per-op catch handles them and routes either as transport-fault
            // (P1.4 walker) or as a normal op failure (TransferDoneFrame error).
        }
    }

    // Heuristic match on the exception message: Renci's SFTP layer surfaces
    // "exists"-shaped errors with messages like "File exists" or "Directory
    // already exists". The exact subclass varies (sometimes SshException,
    // sometimes a more specific subtype), but the message string is the
    // stable signal across server implementations. Case-insensitive substring
    // match keeps the heuristic forgiving across server-vendor wording.
    private static bool LooksLikeExistsRace(Renci.SshNet.Common.SshException ex) =>
        ex.Message.IndexOf("exists", StringComparison.OrdinalIgnoreCase) >= 0;

    // Production wrapper around Renci's SftpClient that adapts its API to
    // the ISftpBackend contract: TryGetIsDirectory translates Renci's
    // "throw SftpPathNotFoundException to indicate not-found" convention
    // into the bool/out-bool shape the walker uses.
    private sealed class RenciSftpBackend : ISftpBackend
    {
        private readonly SftpClient _client;
        public RenciSftpBackend(SftpClient client) { _client = client; }

        public void CreateDirectory(string path) => _client.CreateDirectory(path);

        public bool TryGetIsDirectory(string path, out bool isDirectory)
        {
            try
            {
                isDirectory = _client.GetAttributes(path).IsDirectory;
                return true;
            }
            catch (SftpPathNotFoundException)
            {
                // "Not found" is not an error — just means we should attempt
                // to create. The walker's caller distinguishes "found and not
                // a directory" (false return + isDirectory=false would be a
                // bug) from "not found at all" (false return + isDirectory=false,
                // which is the only case we surface here).
                isDirectory = false;
                return false;
            }
        }
    }
    public void Rename(string fromFullPath, string toFullPath) => _client.RenameFile(fromFullPath, toFullPath);
    public void ChangePermissions(string remotePath, short octalMode) => _client.ChangePermissions(remotePath, octalMode);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Disconnect();
        DisposeClientResources();
    }

    private void DisposeClientResources()
    {
        try { _client.Dispose(); } catch { }
        try { _connectionInfoOwner.Dispose(); } catch { }
    }

    private static string FormatPermissions(ISftpFile f)
    {
        Span<char> chars = stackalloc char[10];
        chars[0] = f.IsDirectory ? 'd' : (f.IsSymbolicLink ? 'l' : '-');
        chars[1] = f.OwnerCanRead     ? 'r' : '-';
        chars[2] = f.OwnerCanWrite    ? 'w' : '-';
        chars[3] = f.OwnerCanExecute  ? 'x' : '-';
        chars[4] = f.GroupCanRead     ? 'r' : '-';
        chars[5] = f.GroupCanWrite    ? 'w' : '-';
        chars[6] = f.GroupCanExecute  ? 'x' : '-';
        chars[7] = f.OthersCanRead    ? 'r' : '-';
        chars[8] = f.OthersCanWrite   ? 'w' : '-';
        chars[9] = f.OthersCanExecute ? 'x' : '-';
        return new string(chars);
    }
}
