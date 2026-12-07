// TheConnectorApp/FtpAlgEndpoint.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;

namespace TheConnectorApp;

/// <summary>
/// FTP-aware Application Layer Gateway endpoint implementing <see cref="IStableEndpoint"/>.
/// Accepts FTP client connections, opens an SSH channel to the remote FTP server,
/// and proxies control traffic while intercepting and rewriting PASV/EPSV responses
/// to redirect data channels through SSH tunnels.
/// </summary>
internal sealed class FtpAlgEndpoint : IStableEndpoint
{
    private readonly TcpListener _listener;
    private readonly string _remoteHost;
    private readonly uint _remotePort;
    private readonly Func<TcpListener> _createDataListener;
    private readonly Func<NetworkStream, Memory<byte>, CancellationToken, ValueTask<int>> _readClientAuth;
    private readonly CancellationTokenSource _cts = new();
    private ITunnelTransport? _transport;
    private readonly object _transportLock = new();
    private int _disposed;

    private readonly object _credentialLock = new();
    private string? _realUser;
    private string? _realPass;
    private string? _sessionUser;
    private string? _sessionPass;
    private CancellationTokenSource? _credentialLifetimeCts;
    private int _activeDataListenerCount;

    private static readonly TimeSpan DataListenerTimeout = TimeSpan.FromSeconds(30);
    private const int MaxControlLineLength = 64 * 1024;

    public TunnelKind Kind { get; }

    /// <summary>Tab slug used to tag log records. Set by TunnelEndpointLease
    /// when the owning ConnectionContext binds its tail+IP.</summary>
    public string? TabSlug { get; set; }

    public FtpAlgEndpoint(TunnelKind kind, string remoteHost, uint remotePort)
        : this(kind, remoteHost, remotePort, () => new TcpListener(IPAddress.Loopback, 0))
    {
    }

    internal FtpAlgEndpoint(
        TunnelKind kind,
        string remoteHost,
        uint remotePort,
        Func<TcpListener> createDataListener,
        Func<NetworkStream, Memory<byte>, CancellationToken, ValueTask<int>>? readClientAuth = null)
    {
        Kind = kind;
        _remoteHost = remoteHost;
        _remotePort = remotePort;
        _createDataListener = createDataListener
            ?? throw new ArgumentNullException(nameof(createDataListener));
        _readClientAuth = readClientAuth
            ?? ((stream, buffer, ct) => stream.ReadAsync(buffer, ct));
        _listener = new TcpListener(IPAddress.Loopback, 0); // OS-assigned
    }

    /// <summary>Reads bound port from listener. Only valid after Start().</summary>
    public uint LocalPort => (uint)((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>
    /// Reads bound IP literal from the listener. Only valid after Start().
    /// FTP ALG always binds <see cref="IPAddress.Loopback"/> (the v6.6.0 plan
    /// keeps aliases SFCS-only), so the derived value is "127.0.0.1" in
    /// practice — the derivation, not the literal, is what
    /// <see cref="IStableEndpoint"/> consumers can rely on.
    /// </summary>
    public string LocalHost => ((IPEndPoint)_listener.LocalEndpoint).Address.ToString();

    internal int ActiveDataListenerCountForTest => Volatile.Read(ref _activeDataListenerCount);

    public void Start()
    {
        _listener.Start();
        _ = AcceptLoopAsync(_cts.Token);
    }

    public void AttachTransport(ITunnelTransport transport)
    {
        lock (_transportLock) { _transport = transport; }
    }

    public void DetachTransport()
    {
        lock (_transportLock) { _transport = null; }
    }

    private static readonly char[] AlphanumChars =
        "abcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

    /// <summary>
    /// Provisions a session token pair for the given real credentials.
    /// Called by ConnectionContext at FTP launch time.
    /// Returns (sessionUser, sessionPass) for the external tool URL.
    /// Reuses the existing token if real credentials haven't changed.
    /// </summary>
    public (string SessionUser, string SessionPass) PrepareSession(string realUser, string realPass)
    {
        if (string.IsNullOrEmpty(realUser))
            throw new ArgumentException("Value cannot be null or empty.", nameof(realUser));
        if (string.IsNullOrEmpty(realPass))
            throw new ArgumentException("Value cannot be null or empty.", nameof(realPass));
        if (ContainsLineBreak(realUser))
            throw new ArgumentException("Value cannot contain CR or LF.", nameof(realUser));
        if (ContainsLineBreak(realPass))
            throw new ArgumentException("Value cannot contain CR or LF.", nameof(realPass));

        CancellationTokenSource? previousLifetime = null;
        (string SessionUser, string SessionPass) result;
        lock (_credentialLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // Reuse existing tokens if real credentials haven't changed
            if (_sessionUser is not null && _sessionPass is not null &&
                _realUser == realUser && _realPass == realPass)
            {
                return (_sessionUser, _sessionPass);
            }

            // Generate new token pair
            previousLifetime = _credentialLifetimeCts;
            CancelCredentialLifetime(previousLifetime);
            _realUser = realUser;
            _realPass = realPass;
            _sessionUser = "s_" + GenerateRandomAlphanumeric(8);
            _sessionPass = GenerateRandomAlphanumeric(16);
            _credentialLifetimeCts = new CancellationTokenSource();
            result = (_sessionUser, _sessionPass);
        }

        previousLifetime?.Dispose();
        return result;
    }

    /// <summary>
    /// Clears all session and real credential state.
    /// Called on tail clear, tab close, or dispose.
    /// </summary>
    public void ClearSession()
    {
        CancellationTokenSource? credentialLifetime;
        lock (_credentialLock)
        {
            credentialLifetime = _credentialLifetimeCts;
            _credentialLifetimeCts = null;
            _realUser = null;
            _realPass = null;
            _sessionUser = null;
            _sessionPass = null;
            CancelCredentialLifetime(credentialLifetime);
        }

        credentialLifetime?.Dispose();
    }

    private static void CancelCredentialLifetime(CancellationTokenSource? lifetime)
    {
        if (lifetime is null) return;
        try { lifetime.Cancel(); } catch { }
    }

    private static string GenerateRandomAlphanumeric(int length)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = AlphanumChars[RandomNumberGenerator.GetInt32(AlphanumChars.Length)];
        return new string(chars);
    }

    private static bool ContainsLineBreak(string value) =>
        value.Contains('\r') || value.Contains('\n');

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                NetLog.TrafficError(NetLogCategory.Ftp, TabSlug, "alg.accept.error", ex,
                    new Dictionary<string, object?>
                    {
                        // local_host stays "127.0.0.1" for FTP ALG (no alias),
                        // but the field shape now matches TunnelEndpoint frames
                        // so log consumers can join on (local_host, local_port).
                        ["local_host"] = LocalHost,
                        ["local_port"] = (int)LocalPort,
                        ["remote_host"] = _remoteHost,
                        ["remote_port"] = (int)_remotePort,
                    });
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        TunnelStream? controlChannel = null;
        var dataListeners = new DataListenerRegistry(this);
        var pasv = new PasvState();
        var replyReader = new FtpReplyReader();

        try
        {
            // Snapshot transport under lock — same TOCTOU rule as TunnelEndpoint
            ITunnelTransport? transport;
            lock (_transportLock) { transport = _transport; }

            if (transport is null)
            {
                client.Close();
                return;
            }

            // Open control channel to remote FTP server
            controlChannel = await transport.OpenForwardStreamAsync(_remoteHost, _remotePort, ct);
            var serverStream = controlChannel.Stream;
            var clientStream = client.GetStream();

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sessionCt = sessionCts.Token;

            // ── Phase 1: Read 220 banner from server, forward to client ──
            var bannerReply = await replyReader.ReadReplyAsync(serverStream, sessionCt);
            await WriteRawAsync(clientStream, bannerReply.RawBytes, sessionCt);

            if (bannerReply.Code != 220)
            {
                // Server didn't send a valid banner — close
                return;
            }

            // ── Phase 2: Serial auth — read USER/PASS from client ──
            const int maxAuthLineLength = 4096; // guard against unbounded line accumulation
            string? clientUser = null;
            var authLineBuffer = new StringBuilder();
            var authBuf = new byte[4096];
            bool authenticated = false;
            byte[] initialClientBytes = Array.Empty<byte>();

            // Read lines from client until auth completes or fails
            while (!authenticated && !sessionCt.IsCancellationRequested)
            {
                var read = await _readClientAuth(clientStream, authBuf, sessionCt);
                if (read == 0) return; // Client disconnected

                for (int i = 0; i < read; i++)
                {
                    var ch = (char)authBuf[i];
                    authLineBuffer.Append(ch);
                    if (authLineBuffer.Length > maxAuthLineLength)
                        return; // Malformed client — disconnect

                    if (ch == '\n' && authLineBuffer.Length >= 2 &&
                        authLineBuffer[authLineBuffer.Length - 2] == '\r')
                    {
                        var line = authLineBuffer.ToString(0, authLineBuffer.Length - 2);
                        authLineBuffer.Clear();

                        if (clientUser is null &&
                            line.StartsWith("USER ", StringComparison.OrdinalIgnoreCase))
                        {
                            // Store client's USER, reply 331 (don't touch server yet)
                            clientUser = line.Substring(5);
                            var reply331 = Encoding.ASCII.GetBytes("331 Password required.\r\n");
                            await clientStream.WriteAsync(reply331, sessionCt);
                        }
                        else if (clientUser is not null &&
                                 line.StartsWith("PASS ", StringComparison.OrdinalIgnoreCase))
                        {
                            var clientPass = line.Substring(5);

                            // Validate at PASS time so ClearSession/PrepareSession
                            // invalidates clients still waiting to finish login.
                            string? realUser, realPass, sessionUser, sessionPass;
                            CancellationToken credentialLifetime;
                            lock (_credentialLock)
                            {
                                realUser = _realUser;
                                realPass = _realPass;
                                sessionUser = _sessionUser;
                                sessionPass = _sessionPass;
                                credentialLifetime = _credentialLifetimeCts?.Token ?? default;
                            }

                            if (realUser is null || realPass is null ||
                                sessionUser is null || sessionPass is null ||
                                !credentialLifetime.CanBeCanceled)
                            {
                                var reply530 = Encoding.ASCII.GetBytes("530 Login incorrect.\r\n");
                                await clientStream.WriteAsync(reply530, sessionCt);
                                return;
                            }

                            using var credentialCancellation = credentialLifetime.Register(
                                static state => ((CancellationTokenSource)state!).Cancel(),
                                sessionCts);

                            // Validate session tokens using constant-time comparison
                            // to prevent timing side-channel extraction
                            bool userOk = CryptographicOperations.FixedTimeEquals(
                                Encoding.UTF8.GetBytes(clientUser),
                                Encoding.UTF8.GetBytes(sessionUser));
                            bool passOk = CryptographicOperations.FixedTimeEquals(
                                Encoding.UTF8.GetBytes(clientPass),
                                Encoding.UTF8.GetBytes(sessionPass));
                            if (!userOk || !passOk)
                            {
                                var reply530 = Encoding.ASCII.GetBytes("530 Login incorrect.\r\n");
                                await clientStream.WriteAsync(reply530, sessionCt);
                                return; // Close connection on invalid token
                            }

                            // Valid token — perform upstream auth with real credentials
                            var upstreamOk = await PerformUpstreamAuthAsync(
                                serverStream, clientStream, realUser, realPass, replyReader, sessionCt);

                            if (!upstreamOk)
                                return; // Server rejected real credentials — close

                            authenticated = true;
                            // Preserve any remaining bytes for the post-auth parser.
                            // Forwarding them directly would let a pipelined AUTH
                            // or active-mode command bypass the proxy's command filter.
                            int remaining = read - (i + 1);
                            if (remaining > 0)
                                initialClientBytes = authBuf.AsSpan(i + 1, remaining).ToArray();
                            break; // exit the for loop — remaining bytes are parsed below
                        }
                        else if (IsBlockedClientCommand(line))
                        {
                            // AUTH negotiation and active-mode commands — reject even before auth.
                            var reply502 = Encoding.ASCII.GetBytes("502 Command not implemented.\r\n");
                            await clientStream.WriteAsync(reply502, sessionCt);
                        }
                        else
                        {
                            // Pre-auth non-USER/PASS command — reject, don't forward
                            var reply530 = Encoding.ASCII.GetBytes("530 Not logged in.\r\n");
                            await clientStream.WriteAsync(reply530, sessionCt);
                        }
                    }
                }
            }

            if (!authenticated) return;

            // ── Phase 3: Bidirectional copy with PASV/EPSV inspection ──
            // Serialize writes to clientStream — CopyClientToServerAsync can write
            // 502 replies while CopyServerToClientAsync writes server responses.
            // Without this, reply ordering can be corrupted (502 spliced into a
            // multi-line server reply).
            using var clientWriteLock = new SemaphoreSlim(1, 1);
            var clientToServer = Task.Run(async () =>
            {
                try
                {
                    await CopyClientToServerAsync(
                        clientStream, serverStream, clientWriteLock, initialClientBytes, sessionCt);
                }
                catch { }
                finally { sessionCts.Cancel(); }
            }, CancellationToken.None);

            var serverToClient = Task.Run(async () =>
            {
                try
                {
                    await CopyServerToClientAsync(
                        serverStream, clientStream, clientWriteLock, transport,
                        dataListeners, pasv, replyReader.TakeBufferedBytes(), sessionCt);
                }
                catch { }
                finally { sessionCts.Cancel(); }
            }, CancellationToken.None);

            await Task.WhenAny(clientToServer, serverToClient, controlChannel.Completion);
            sessionCts.Cancel();
            await Task.WhenAll(clientToServer, serverToClient);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { } // expected: peer disconnect
        catch (Exception ex)
        {
            NetLog.TrafficError(NetLogCategory.Ftp, TabSlug, "alg.session.error", ex,
                new Dictionary<string, object?>
                {
                    ["local_host"] = LocalHost,
                    ["local_port"] = (int)LocalPort,
                    ["remote_host"] = _remoteHost,
                    ["remote_port"] = (int)_remotePort,
                });
        }
        finally
        {
            // Session cleanup — dispose all data listeners
            DisposePendingPasvListener(pasv, dataListeners);
            dataListeners.DisposeAll();

            if (controlChannel != null)
                try { await controlChannel.DisposeAsync(); } catch { }

            try { client.Close(); } catch { }
        }
    }

    /// <summary>
    /// Client → Server direction: buffer lines, intercept AUTH and active-mode commands.
    /// </summary>
    private static async Task CopyClientToServerAsync(
        NetworkStream clientStream, Stream serverStream,
        SemaphoreSlim clientWriteLock, byte[] initialClientBytes, CancellationToken ct)
    {
        var lineBuffer = new StringBuilder();
        var buf = new byte[4096];

        async Task ProcessBufferAsync(byte[] source, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var ch = (char)source[i];
                lineBuffer.Append(ch);
                if (lineBuffer.Length > MaxControlLineLength)
                    throw new InvalidDataException("FTP client control line exceeds the maximum length.");

                if (ch == '\n' && lineBuffer.Length >= 2 &&
                    lineBuffer[lineBuffer.Length - 2] == '\r')
                {
                    // Complete line received (ending with \r\n)
                    var line = lineBuffer.ToString(0, lineBuffer.Length - 2); // Strip \r\n
                    lineBuffer.Clear();

                    if (IsBlockedClientCommand(line))
                    {
                        // Send 502 directly to client — must serialize with server-to-client
                        // writes to prevent reply interleaving on the client stream.
                        var reply = Encoding.ASCII.GetBytes("502 Command not implemented.\r\n");
                        await clientWriteLock.WaitAsync(ct);
                        try { await clientStream.WriteAsync(reply, ct); }
                        finally { clientWriteLock.Release(); }
                    }
                    else
                    {
                        // Forward verbatim (with \r\n restored).
                        // Use Latin1 to preserve high-byte characters in paths/commands.
                        await WriteLineAsync(serverStream, line + "\r\n", ct);
                    }
                }
            }
        }

        if (initialClientBytes.Length > 0)
            await ProcessBufferAsync(initialClientBytes, initialClientBytes.Length);

        while (!ct.IsCancellationRequested)
        {
            var read = await clientStream.ReadAsync(buf, ct);
            if (read == 0) break;

            await ProcessBufferAsync(buf, read);
        }
    }

    /// <summary>
    /// Returns true if this client command should be intercepted and rejected.
    /// </summary>
    private static bool IsBlockedClientCommand(string line)
    {
        return HasCommandVerb(line, "AUTH")
            || HasCommandVerb(line, "PORT")
            || HasCommandVerb(line, "EPRT")
            || HasCommandVerb(line, "LPRT");
    }

    private static bool HasCommandVerb(string line, string verb) =>
        line.Equals(verb, StringComparison.OrdinalIgnoreCase)
        || (line.Length > verb.Length
            && line.StartsWith(verb, StringComparison.OrdinalIgnoreCase)
            && char.IsWhiteSpace(line[verb.Length]));

    /// <summary>
    /// Server → Client direction: buffer lines, intercept and rewrite PASV/EPSV responses.
    /// </summary>
    /// <summary>Mutable holder for the pending PASV listener — avoids ref params in async methods.</summary>
    private sealed class PasvState
    {
        public TcpListener? Listener;
        public CancellationTokenSource? Cts;
    }

    private sealed class DataListenerRegistry
    {
        private readonly object _lock = new();
        private readonly List<(TcpListener Listener, CancellationTokenSource Cts)> _entries = new();
        private readonly FtpAlgEndpoint _owner;

        public DataListenerRegistry(FtpAlgEndpoint owner) => _owner = owner;

        public void Add(TcpListener listener, CancellationTokenSource cts)
        {
            lock (_lock) _entries.Add((listener, cts));
            Interlocked.Increment(ref _owner._activeDataListenerCount);
        }

        public void Release(TcpListener listener)
        {
            (TcpListener Listener, CancellationTokenSource Cts)? entry = null;
            lock (_lock)
            {
                var index = _entries.FindIndex(e => ReferenceEquals(e.Listener, listener));
                if (index >= 0)
                {
                    entry = _entries[index];
                    _entries.RemoveAt(index);
                }
            }

            if (entry.HasValue)
            {
                DisposeListener(entry.Value.Listener, entry.Value.Cts);
                Interlocked.Decrement(ref _owner._activeDataListenerCount);
            }
        }

        public void DisposeAll()
        {
            List<(TcpListener Listener, CancellationTokenSource Cts)> snapshot;
            lock (_lock)
            {
                snapshot = new List<(TcpListener Listener, CancellationTokenSource Cts)>(_entries);
                _entries.Clear();
            }

            foreach (var entry in snapshot)
            {
                DisposeListener(entry.Listener, entry.Cts);
                Interlocked.Decrement(ref _owner._activeDataListenerCount);
            }
        }

        private static void DisposeListener(TcpListener listener, CancellationTokenSource cts)
        {
            try { listener.Stop(); } catch { }
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch { }
        }
    }

    private sealed class FtpReplyReader
    {
        private readonly List<byte> _buffer = new();

        public async Task<(int Code, byte[] RawBytes)> ReadReplyAsync(Stream stream, CancellationToken ct)
        {
            const int maxReplyLength = 64 * 1024;
            var readBuffer = new byte[1024];

            while (true)
            {
                if (TryParseReply(_buffer, out var code, out var consumedLength))
                {
                    var rawBytes = _buffer.GetRange(0, consumedLength).ToArray();
                    _buffer.RemoveRange(0, consumedLength);
                    return (code, rawBytes);
                }

                var read = await stream.ReadAsync(readBuffer, ct);
                if (read == 0)
                    throw new IOException("Connection closed while reading FTP reply.");

                if (_buffer.Count + read > maxReplyLength)
                    throw new IOException("FTP reply exceeded maximum length.");

                for (int i = 0; i < read; i++)
                    _buffer.Add(readBuffer[i]);
            }
        }

        public byte[] TakeBufferedBytes()
        {
            if (_buffer.Count == 0)
                return Array.Empty<byte>();

            var bytes = _buffer.ToArray();
            _buffer.Clear();
            return bytes;
        }

        private static bool TryParseReply(List<byte> buffer, out int code, out int consumedLength)
        {
            code = 0;
            consumedLength = 0;

            if (buffer.Count == 0)
                return false;

            var text = Encoding.Latin1.GetString(buffer.ToArray());
            if (!text.Contains("\r\n", StringComparison.Ordinal))
                return false;

            var lines = text.Split("\r\n");
            var firstLine = lines.Length > 0 ? lines[0] : string.Empty;
            if (firstLine.Length < 3
                || !char.IsDigit(firstLine[0])
                || !char.IsDigit(firstLine[1])
                || !char.IsDigit(firstLine[2]))
                return false;

            code = (firstLine[0] - '0') * 100 + (firstLine[1] - '0') * 10 + (firstLine[2] - '0');
            var endsWithCrLf = text.EndsWith("\r\n", StringComparison.Ordinal);
            var lineCount = endsWithCrLf ? lines.Length : lines.Length - 1;

            for (int i = 0; i < lineCount; i++)
            {
                var line = lines[i];
                consumedLength += line.Length + 2;
                if (line.Length < 3)
                    continue;

                if (char.IsDigit(line[0])
                    && char.IsDigit(line[1])
                    && char.IsDigit(line[2])
                    && (line[0] - '0') * 100 + (line[1] - '0') * 10 + (line[2] - '0') == code
                    && (line.Length == 3 || line[3] == ' '))
                {
                    consumedLength = Math.Min(consumedLength, buffer.Count);
                    return true;
                }
            }

            consumedLength = 0;
            return false;
        }
    }

    private async Task CopyServerToClientAsync(
        Stream serverStream, NetworkStream clientStream,
        SemaphoreSlim clientWriteLock,
        ITunnelTransport transport,
        DataListenerRegistry dataListeners,
        PasvState pasv,
        byte[] initialServerBytes,
        CancellationToken ct)
    {
        var lineBuffer = new StringBuilder();
        var buf = new byte[4096];

        async Task ProcessBufferAsync(byte[] source, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var ch = (char)source[i];
                lineBuffer.Append(ch);
                if (lineBuffer.Length > MaxControlLineLength)
                    throw new InvalidDataException("FTP server control line exceeds the maximum length.");

                if (ch == '\n' && lineBuffer.Length >= 2 &&
                    lineBuffer[lineBuffer.Length - 2] == '\r')
                {
                    var line = lineBuffer.ToString(0, lineBuffer.Length - 2);
                    lineBuffer.Clear();

                    string? rewritten = null;
                    bool isPasvReply = false;

                    if (line.StartsWith("227 "))
                    {
                        isPasvReply = true;
                        rewritten = HandlePasv(
                            line, transport, dataListeners, pasv, ct);
                    }
                    else if (line.StartsWith("229 "))
                    {
                        isPasvReply = true;
                        rewritten = HandleEpsv(
                            line, transport, dataListeners, pasv, ct);
                    }

                    // If PASV/EPSV rewrite failed, send error instead of raw
                    // server IP/port that is unreachable through the tunnel
                    var outLine = rewritten ?? (isPasvReply
                        ? "425 Failed to parse data channel response."
                        : line);
                    // Serialize with client-to-server 502 replies to prevent interleaving.
                    await clientWriteLock.WaitAsync(ct);
                    try { await WriteLineAsync(clientStream, outLine + "\r\n", ct); }
                    finally { clientWriteLock.Release(); }
                }
            }
        }

        if (initialServerBytes.Length > 0)
            await ProcessBufferAsync(initialServerBytes, initialServerBytes.Length);

        while (!ct.IsCancellationRequested)
        {
            var read = await serverStream.ReadAsync(buf, ct);
            if (read == 0) break;

            await ProcessBufferAsync(buf, read);
        }
    }

    /// <summary>
    /// Parses a 227 PASV response, creates a one-shot data listener, and returns
    /// a rewritten response pointing at the local ephemeral port.
    /// </summary>
    private string? HandlePasv(
        string line,
        ITunnelTransport transport,
        DataListenerRegistry dataListeners,
        PasvState pasv,
        CancellationToken ct)
    {
        // Find last (...) group
        int close = line.LastIndexOf(')');
        if (close < 0) return null;
        int open = line.LastIndexOf('(', close);
        if (open < 0) return null;

        var inner = line.Substring(open + 1, close - open - 1);
        var parts = inner.Split(',');
        if (parts.Length != 6) return null;

        if (!int.TryParse(parts[4], out int p1) || !int.TryParse(parts[5], out int p2))
            return null;
        if (p1 < 0 || p1 > 255 || p2 < 0 || p2 > 255)
            return null;

        uint serverPasvPort = (uint)(p1 * 256 + p2);
        if (serverPasvPort == 0 || serverPasvPort > 65535)
            return null; // triggers 425 error reply on control channel

        // Dispose prior unused PASV listener
        DisposePendingPasvListener(pasv, dataListeners);

        // Create one-shot local listener
        var (dataListener, dataCts, ephPort) = CreateDataListener(ct, dataListeners);
        pasv.Listener = dataListener;
        pasv.Cts = dataCts;

        // Start one-shot accept in background
        _ = OneShotDataAcceptAsync(dataListener, transport, _remoteHost, serverPasvPort, dataCts, dataListeners);

        // Rewrite response
        int ep1 = (int)(ephPort / 256);
        int ep2 = (int)(ephPort % 256);
        return $"227 Entering Passive Mode (127,0,0,1,{ep1},{ep2})";
    }

    /// <summary>
    /// Parses a 229 EPSV response, creates a one-shot data listener, and returns
    /// a rewritten response pointing at the local ephemeral port.
    /// </summary>
    private string? HandleEpsv(
        string line,
        ITunnelTransport transport,
        DataListenerRegistry dataListeners,
        PasvState pasv,
        CancellationToken ct)
    {
        // Find (...) group
        int open = line.IndexOf('(');
        if (open < 0) return null;
        int close = line.IndexOf(')', open);
        if (close < 0) return null;

        var inner = line.Substring(open + 1, close - open - 1);
        if (inner.Length < 5) return null; // minimum: d d d port d

        // First char inside parens is delimiter (RFC 2428)
        char delim = inner[0];
        var segments = inner.Split(delim);
        // Expected format: empty, empty, empty, port, empty (5 segments for |||port|)
        if (segments.Length < 4) return null;

        if (!uint.TryParse(segments[3], out uint serverEpsvPort))
            return null;
        if (serverEpsvPort == 0 || serverEpsvPort > 65535)
            return null;

        // Dispose prior unused PASV listener
        DisposePendingPasvListener(pasv, dataListeners);

        // Create one-shot local listener
        var (dataListener, dataCts, ephPort) = CreateDataListener(ct, dataListeners);
        pasv.Listener = dataListener;
        pasv.Cts = dataCts;

        // Start one-shot accept in background
        _ = OneShotDataAcceptAsync(dataListener, transport, _remoteHost, serverEpsvPort, dataCts, dataListeners);

        // Always rewrite using | as delimiter
        return $"229 Entering Extended Passive Mode (|||{ephPort}|)";
    }

    private (TcpListener Listener, CancellationTokenSource Cts, uint LocalPort) CreateDataListener(
        CancellationToken ct,
        DataListenerRegistry dataListeners)
    {
        TcpListener? listener = _createDataListener();
        CancellationTokenSource? dataCts = null;
        try
        {
            listener.Start();
            var localPort = (uint)((IPEndPoint)listener.LocalEndpoint).Port;
            dataCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dataListeners.Add(listener, dataCts);

            var result = (listener, dataCts, localPort);
            listener = null;
            dataCts = null;
            return result;
        }
        finally
        {
            try { listener?.Dispose(); } catch { }
            try { dataCts?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Disposes the prior pending PASV listener if any (prevents accumulation).
    /// </summary>
    private static void DisposePendingPasvListener(PasvState pasv, DataListenerRegistry dataListeners)
    {
        if (pasv.Listener != null)
        {
            dataListeners.Release(pasv.Listener);
            pasv.Listener = null;
            pasv.Cts = null;
        }
    }

    /// <summary>
    /// Accepts exactly one connection on the data listener, forwards it through SSH,
    /// then disposes the listener. Times out after 30 seconds.
    /// </summary>
    private static async Task OneShotDataAcceptAsync(
        TcpListener listener,
        ITunnelTransport transport,
        string remoteHost,
        uint remotePort,
        CancellationTokenSource dataCts,
        DataListenerRegistry dataListeners)
    {
        var ct = dataCts.Token;
        try
        {
            using var timeoutCts = new CancellationTokenSource(DataListenerTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var dataClient = await listener.AcceptTcpClientAsync(linked.Token);
            try { listener.Stop(); } catch { }

            try
            {
                await transport.ForwardConnectionAsync(
                    dataClient.Client, remoteHost, remotePort, null, ct);
            }
            catch { }
            finally
            {
                try { dataClient.Close(); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch { }
        finally
        {
            dataListeners.Release(listener);
        }
    }

    /// <summary>
    /// Writes a string (must include \r\n) to a stream.
    /// Uses Latin1 (ISO-8859-1) to preserve high-byte characters in
    /// passwords — Encoding.ASCII silently replaces them with '?'.
    /// </summary>
    private static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        var bytes = Encoding.Latin1.GetBytes(line);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>
    /// Writes raw bytes to a stream.
    /// </summary>
    private static async Task WriteRawAsync(Stream stream, byte[] data, CancellationToken ct)
    {
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>
    /// Sends real USER/PASS to the CCS FTP server and forwards the result to the client.
    /// Returns true if authentication succeeded (2xx reply), false otherwise.
    /// </summary>
    private static async Task<bool> PerformUpstreamAuthAsync(
        Stream serverStream, Stream clientStream,
        string realUser, string realPass, FtpReplyReader replyReader, CancellationToken ct)
    {
        // Send real USER to server
        await WriteLineAsync(serverStream, $"USER {realUser}\r\n", ct);
        var userReply = await replyReader.ReadReplyAsync(serverStream, ct);

        if (userReply.Code == 230)
        {
            // Server accepted without password — forward to client
            await WriteRawAsync(clientStream, userReply.RawBytes, ct);
            return true;
        }

        if (userReply.Code != 331)
        {
            // Unexpected response — forward to client, auth failed
            await WriteRawAsync(clientStream, userReply.RawBytes, ct);
            return false;
        }

        // Server wants password — send real PASS
        await WriteLineAsync(serverStream, $"PASS {realPass}\r\n", ct);
        var passReply = await replyReader.ReadReplyAsync(serverStream, ct);

        // Forward final auth result to client
        await WriteRawAsync(clientStream, passReply.RawBytes, ct);
        return passReply.Code >= 200 && passReply.Code < 300;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ClearSession();
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
