using System.Collections.Generic;
using System.Net.Sockets;
using System.Reflection;
using Renci.SshNet;
using TheConnectorApp.Services;

namespace TheConnectorApp;

internal sealed partial class SshConnectionManager : IDisposable, ITunnelTransport, IVncCommandRunner
{
    private readonly object _clientLock = new();
    private readonly ISshHostKeyVerifier _hostKeyVerifier;
    private SshClient? _client;
    private Func<SshHostKeyIdentity>? _mainIdentityProvider;
    private Func<SshHostKeyIdentity>? _ccsIdentityProvider;

    // Per-tab forwarding budget: runs blocking channel open+Bind on dedicated threads so a
    // slow/flaky tail cannot starve the shared ThreadPool (see TabForwardingExecutor).
    private readonly TabForwardingExecutor _forwarding;

    // Reflection handles for SSH.NET internals (ISession, IChannelDirectTcpip).
    // These types are internal in SSH.NET 2026.0.0, but this is the same code path
    // that ForwardedPortLocal uses. Cached once to avoid repeated lookups.
    // Verified against SSH.NET 2026.0.0 — re-verify on any version upgrade.
    private static readonly PropertyInfo SessionProp =
        typeof(SshClient).BaseType!.GetProperty("Session", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo CreateChannelMethod =
        SessionProp.PropertyType.GetMethod("CreateChannelDirectTcpip")!;
    private static readonly MethodInfo ChannelOpenMethod =
        CreateChannelMethod.ReturnType.GetMethod("Open")!;
    private static readonly MethodInfo ChannelBindMethod =
        CreateChannelMethod.ReturnType.GetMethod("Bind")!;

    private const string ExpectedSshNetVersion = "2026.0.0";

    // Tunnel keepalive cadence. SSH.NET sends a periodic IGNORE packet so an
    // otherwise-idle tunnel keeps writing; a dropped/half-dead link then surfaces
    // (the message loop errors → IsConnected flips false) instead of reading
    // "connected" forever. The 2s health timer picks that up and fires
    // ConnectionLost → existing auto-recovery. SSH.NET's keepalive only SENDS (it
    // does not disconnect on a missing response), so a slow-but-alive aircraft
    // link is never false-dropped — only a genuinely broken socket trips it.
    // Conservative 15s: detects within ~interval + TCP timeout without churn.
    private static readonly TimeSpan SshKeepAliveInterval = TimeSpan.FromSeconds(15);

    /// <summary>Tab slug used to tag log records. Set by ConnectionContext
    /// when tail+IP change; used for every SSH / channel log record for the
    /// lifetime of the session.</summary>
    public string? TabSlug { get; set; }

    static SshConnectionManager()
    {
        if (SessionProp is null || CreateChannelMethod is null || ChannelOpenMethod is null || ChannelBindMethod is null)
            throw new InvalidOperationException(
                "SSH.NET internal API changed — ITunnelTransport reflection handles could not be resolved. " +
                $"Re-verify against the current SSH.NET version (expected {ExpectedSshNetVersion}).");

        var actualVersion = typeof(SshClient).Assembly.GetName().Version?.ToString(3);
        if (actualVersion is not null && actualVersion != ExpectedSshNetVersion)
            NetLog.Warn(NetLogCategory.Ssh, null, "sshnet.version.mismatch",
                $"expected {ExpectedSshNetVersion}, found {actualVersion}");
    }

    public SshConnectionManager(ISshHostKeyVerifier? hostKeyVerifier = null)
    {
        _hostKeyVerifier = hostKeyVerifier ?? new SshHostKeyVerifier(
            new SshKnownHostsStore(),
            _ => SshHostKeyPromptDecision.Reject);
        // slugProvider reads TabSlug live so saturation logs carry the current tab slug.
        _forwarding = new TabForwardingExecutor(slugProvider: () => TabSlug);
    }

    internal Func<
        string,
        int,
        string,
        string,
        SshHostKeyIdentity,
        TimeSpan,
        string,
        (bool Success, string Error, SshNetHostKeyGate? HostKeyGate)>? EnsureHostKeyTrustedOnPortOnceForTest { get; set; }

    public void RegisterMainHostKeyIdentityProvider(Func<SshHostKeyIdentity> provider) =>
        _mainIdentityProvider = provider ?? throw new ArgumentNullException(nameof(provider));

    public void RegisterCcsHostKeyIdentityProvider(Func<SshHostKeyIdentity> provider) =>
        _ccsIdentityProvider = provider ?? throw new ArgumentNullException(nameof(provider));

    public bool IsConnected { get { lock (_clientLock) { return _client?.IsConnected == true; } } }

    public async Task<SshConnectResult> ConnectAsync(string host, string username, string password)
    {
        return await Task.Run(() => Connect(host, username, password));
    }

    private SshConnectResult Connect(string host, string username, string password)
    {
        Disconnect();
        var identity = _mainIdentityProvider?.Invoke() ?? SshHostKeyIdentity.ForEndpoint(host, 22, host);

        var first = ConnectOnce(host, username, password, identity);
        if (first.Result.Success || first.HostKeyGate is null || !first.HostKeyGate.HasPendingApproval)
        {
            return first.Result;
        }

        if (!first.HostKeyGate.PromptForPendingApproval())
        {
            return new SshConnectResult(false, "SSH host key was not trusted.");
        }

        NetLog.Info(NetLogCategory.Ssh, TabSlug, "connect.retry.after_hostkey_accept",
            fields: new Dictionary<string, object?>
            {
                ["host"] = host,
                ["known_host"] = identity.KnownHostName,
            });

        var retry = ConnectOnce(host, username, password, identity);
        return retry.Result;
    }

    private (SshConnectResult Result, SshNetHostKeyGate? HostKeyGate) ConnectOnce(
        string host,
        string username,
        string password,
        SshHostKeyIdentity identity)
    {
        SshClient? newClient = null;
        var slug = TabSlug;
        var startedUtc = DateTime.UtcNow;
        var hostKeyGate = new SshNetHostKeyGate(_hostKeyVerifier, identity, NetLogCategory.Ssh, slug, "main");

        try
        {
            // Use the password constructor so SSH.NET owns and disposes the
            // PasswordConnectionInfo (including its authentication methods)
            // with the client. SshClient(ConnectionInfo) explicitly does not
            // take ownership and previously leaked that disposable object.
            var client = new SshClient(host, username, password);
            newClient = client;
            client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(20);
            client.HostKeyReceived += (_, e) => hostKeyGate.HandleHostKeyReceived(e);
            // Active liveness so a dropped link is detected (→ ConnectionLost →
            // auto-recovery) instead of showing a stale "connected". See SshKeepAliveInterval.
            client.KeepAliveInterval = SshKeepAliveInterval;
            // Surface transport errors in the log (e.g. the keepalive write failing on a
            // dead socket). Detection itself is driven by the 2s health timer observing
            // IsConnected=false; this handler is observability only and must not block.
            client.ErrorOccurred += (_, e) =>
                NetLog.Warn(NetLogCategory.Ssh, slug, "transport.error",
                    e.Exception?.Message ?? "SSH transport error");

            NetLog.Info(NetLogCategory.Ssh, slug, "connect.start",
                fields: new Dictionary<string, object?>
                {
                    ["host"] = host,
                    ["user"] = username,
                });
            client.Connect();
            var elapsedMs = (int)(DateTime.UtcNow - startedUtc).TotalMilliseconds;
            NetLog.Info(NetLogCategory.Ssh, slug, "connect.ok",
                fields: new Dictionary<string, object?>
                {
                    ["host"] = host,
                    ["elapsed_ms"] = elapsedMs,
                });
            lock (_clientLock) { _client = client; _transportGeneration++; }

            return (new SshConnectResult(true, null), hostKeyGate);
        }
        catch (Exception ex)
        {
            if (hostKeyGate.HasPendingApproval)
            {
                NetLog.Warn(NetLogCategory.Ssh, slug, "hostkey.attempt.rejected_for_approval",
                    fields: new Dictionary<string, object?>
                    {
                        ["host"] = host,
                        ["user"] = username,
                        ["known_host"] = identity.KnownHostName,
                        ["error"] = ex.Message,
                    });
            }
            else
            {
                NetLog.Error(NetLogCategory.Ssh, slug, "connect.fail",
                    ex: ex,
                    fields: new Dictionary<string, object?>
                    {
                        ["host"] = host,
                        ["user"] = username,
                    });
            }

            bool assigned;
            lock (_clientLock) { assigned = _client is not null; }
            if (assigned)
            {
                Disconnect();
            }
            else if (newClient is not null)
            {
                try { newClient.Disconnect(); } catch { /* ignore */ }
                try { newClient.Dispose(); } catch { /* ignore */ }
            }
            return (new SshConnectResult(false, ex.Message), hostKeyGate);
        }
    }

    public async Task<(bool Success, string Error, string Output)> RunCommandAsync(
        string command,
        string? input = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        SshClient? client;
        lock (_clientLock) { client = _client; }
        if (client is null || !client.IsConnected) return (false, "Not connected.", string.Empty);
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var cmd = client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(15);

                if (input is null)
                {
                    ct.ThrowIfCancellationRequested();
                    cmd.Execute();
                }
                else
                {
                    ct.ThrowIfCancellationRequested();
                    var asyncResult = cmd.BeginExecute();
                    using (var stdin = cmd.CreateInputStream())
                    using (var writer = new StreamWriter(stdin) { AutoFlush = true })
                    {
                        writer.Write(input);
                    }
                    cmd.EndExecute(asyncResult);
                }

                ct.ThrowIfCancellationRequested();

                var result = cmd.Result ?? string.Empty;
                var error = cmd.Error?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(error) || cmd.ExitStatus != 0)
                {
                    var errMsg = !string.IsNullOrWhiteSpace(error)
                        ? error
                        : $"Exit code {cmd.ExitStatus}";
                    return (false, errMsg, result);
                }
                return (true, string.Empty, result);
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                return (false, ex.Message, string.Empty);
            }
        }, ct);
    }

    public void Disconnect()
    {
        var client = DetachClientForDisconnect();
        if (client is not null)
            DisconnectDetachedClient(client);
    }

    public Task DisconnectInBackgroundAsync()
    {
        // SSH.NET disconnect can block when direct-tcpip channels are wedged.
        // Detach the client synchronously, then finish socket cleanup off the UI path.
        var client = DetachClientForDisconnect();
        if (client is null)
            return Task.CompletedTask;

        return Task.Run(() => DisconnectDetachedClient(client));
    }

    private SshClient? DetachClientForDisconnect()
    {
        SshClient? client;
        lock (_clientLock) { client = _client; _client = null; _transportGeneration++; }
        // Signal outside _clientLock: shell state gates may revalidate the manager.
        // Subscribers only invalidate/schedule channel cleanup; never wait for opens.
        ShellTransportInvalidated?.Invoke();
        if (client is not null)
            NetLog.Info(NetLogCategory.Ssh, TabSlug, "disconnect");
        return client;
    }

    private static void DisconnectDetachedClient(SshClient client)
    {
        try { client.Disconnect(); } catch { /* swallow */ }
        try { client.Dispose(); } catch { /* swallow */ }
    }

    public void Dispose()
    {
        // Tab close only (ConnectionContext.Dispose → here). NOT Disconnect(), which
        // Connect() calls on every reconnect — the executor must survive reconnects so a
        // same-tab reconnect keeps its forwarding budget. Order matters: stop accepting new
        // forwards + cancel queued waiters FIRST, then disconnect so the SSH client closes
        // all channels, which unblocks in-flight Bind() copies and lets them release their
        // (guarded) permits as their dedicated threads exit.
        _forwarding.Dispose();
        _ = DisconnectInBackgroundAsync();
    }

    public async Task<(bool Success, string Error)> EnsureHostKeyTrustedOnPortAsync(
        string host,
        int port,
        string username,
        string password,
        SshHostKeyIdentity identity,
        TimeSpan timeout,
        string source)
    {
        return await Task.Run(() =>
        {
            var first = EnsureHostKeyTrustedOnPortOnce(host, port, username, password, identity, timeout, source);
            if (first.Success || first.HostKeyGate is null || !first.HostKeyGate.HasPendingApproval)
            {
                return (first.Success, first.Error);
            }

            if (!first.HostKeyGate.PromptForPendingApproval())
            {
                return (false, "SSH host key was not trusted.");
            }

            NetLog.Info(NetLogCategory.Ssh, TabSlug, "hostkey.preflight.retry.after_hostkey_accept",
                fields: new Dictionary<string, object?>
                {
                    ["host"] = host,
                    ["port"] = port,
                    ["known_host"] = identity.KnownHostName,
                    ["source"] = source,
                });

            var retry = EnsureHostKeyTrustedOnPortOnce(host, port, username, password, identity, timeout, source);
            return (retry.Success, retry.Error);
        });
    }

    private (bool Success, string Error, SshNetHostKeyGate? HostKeyGate) EnsureHostKeyTrustedOnPortOnce(
        string host,
        int port,
        string username,
        string password,
        SshHostKeyIdentity identity,
        TimeSpan timeout,
        string source)
    {
        if (EnsureHostKeyTrustedOnPortOnceForTest is not null)
        {
            return EnsureHostKeyTrustedOnPortOnceForTest(
                host, port, username, password, identity, timeout, source);
        }

        var hostKeyGate = new SshNetHostKeyGate(_hostKeyVerifier, identity, NetLogCategory.Ssh, TabSlug, source);
        SshClient? client = null;
        OwnedPasswordConnectionInfo? connectionInfo = null;

        try
        {
            connectionInfo = OwnedPasswordConnectionInfo.Create(
                host, port, username, password, timeout);
            client = new SshClient(connectionInfo.Value);
            client.HostKeyReceived += (_, e) => hostKeyGate.HandleHostKeyReceived(e);
            client.Connect();
            return (true, string.Empty, hostKeyGate);
        }
        catch (Exception ex)
        {
            if (hostKeyGate.HasPendingApproval)
            {
                NetLog.Warn(NetLogCategory.Ssh, TabSlug, "hostkey.attempt.rejected_for_approval",
                    fields: new Dictionary<string, object?>
                    {
                        ["host"] = host,
                        ["port"] = port,
                        ["known_host"] = identity.KnownHostName,
                        ["source"] = source,
                        ["error"] = ex.Message,
                    });
            }
            else
            {
                NetLog.Warn(NetLogCategory.Ssh, TabSlug, "hostkey.preflight.fail",
                    ex.Message,
                    fields: new Dictionary<string, object?>
                    {
                        ["host"] = host,
                        ["port"] = port,
                        ["known_host"] = identity.KnownHostName,
                        ["source"] = source,
                    });
            }

            return (false, ex.Message, hostKeyGate);
        }
        finally
        {
            if (client is not null)
            {
                try { client.Disconnect(); } catch { /* ignore */ }
                try { client.Dispose(); } catch { /* ignore */ }
            }
            connectionInfo?.Dispose();
        }
    }

    public async Task<(bool Success, string Error)> RunCommandOnPortAsync(string host, int port, string username, string password, string command, TimeSpan timeout, string? input = null)
    {
        return await Task.Run(() =>
        {
            var identity = _ccsIdentityProvider?.Invoke() ?? SshHostKeyIdentity.ForEndpoint(host, port, host);
            var first = RunCommandOnPortOnce(host, port, username, password, command, timeout, input, identity);
            if (first.Success || first.HostKeyGate is null || !first.HostKeyGate.HasPendingApproval)
            {
                return (first.Success, first.Error);
            }

            if (!first.HostKeyGate.PromptForPendingApproval())
            {
                return (false, "SSH host key was not trusted.");
            }

            NetLog.Info(NetLogCategory.Ssh, TabSlug, "ccs.command.retry.after_hostkey_accept",
                fields: new Dictionary<string, object?>
                {
                    ["host"] = host,
                    ["port"] = port,
                    ["known_host"] = identity.KnownHostName,
                });

            var retry = RunCommandOnPortOnce(host, port, username, password, command, timeout, input, identity);
            return (retry.Success, retry.Error);
        });
    }

    private (bool Success, string Error, SshNetHostKeyGate? HostKeyGate) RunCommandOnPortOnce(
        string host,
        int port,
        string username,
        string password,
        string command,
        TimeSpan timeout,
        string? input,
        SshHostKeyIdentity identity)
    {
        var hostKeyGate = new SshNetHostKeyGate(_hostKeyVerifier, identity, NetLogCategory.Ssh, TabSlug, "ccs-command");

        try
        {
            using var connectionInfo = OwnedPasswordConnectionInfo.Create(
                host, port, username, password, timeout);

            using var client = new SshClient(connectionInfo.Value);
            client.HostKeyReceived += (_, e) => hostKeyGate.HandleHostKeyReceived(e);
            client.Connect();

            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = timeout;
            if (input is null)
            {
                cmd.Execute();
            }
            else
            {
                var asyncResult = cmd.BeginExecute();
                using (var stdin = cmd.CreateInputStream())
                using (var writer = new StreamWriter(stdin) { AutoFlush = true })
                {
                    writer.Write(input);
                }
                cmd.EndExecute(asyncResult);
            }

            var stderr = cmd.Error?.Trim() ?? string.Empty;
            var stdout = cmd.Result?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(stderr) || cmd.ExitStatus != 0)
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(stderr)) parts.Add($"stderr: {stderr}");
                if (!string.IsNullOrWhiteSpace(stdout)) parts.Add($"stdout: {stdout}");
                parts.Add($"exit: {cmd.ExitStatus}");
                return (false, string.Join(" | ", parts), hostKeyGate);
            }

            return (true, string.Empty, hostKeyGate);
        }
        catch (Exception ex)
        {
            if (hostKeyGate.HasPendingApproval)
            {
                NetLog.Warn(NetLogCategory.Ssh, TabSlug, "hostkey.attempt.rejected_for_approval",
                    fields: new Dictionary<string, object?>
                    {
                        ["host"] = host,
                        ["port"] = port,
                        ["known_host"] = identity.KnownHostName,
                        ["source"] = "ccs-command",
                        ["error"] = ex.Message,
                    });
            }

            return (false, ex.Message, hostKeyGate);
        }
    }

    internal sealed class OwnedPasswordConnectionInfo : IDisposable
    {
        private PasswordAuthenticationMethod? _passwordAuthentication;
        private KeyboardInteractiveAuthenticationMethod? _keyboardAuthentication;

        private OwnedPasswordConnectionInfo(
            ConnectionInfo value,
            PasswordAuthenticationMethod passwordAuthentication,
            KeyboardInteractiveAuthenticationMethod keyboardAuthentication)
        {
            Value = value;
            _passwordAuthentication = passwordAuthentication;
            _keyboardAuthentication = keyboardAuthentication;
        }

        public ConnectionInfo Value { get; }

        public static OwnedPasswordConnectionInfo Create(
            string host,
            int port,
            string username,
            string password,
            TimeSpan timeout)
        {
            PasswordAuthenticationMethod? passwordAuthentication = null;
            KeyboardInteractiveAuthenticationMethod? keyboardAuthentication = null;
            try
            {
                passwordAuthentication = new PasswordAuthenticationMethod(username, password);
                keyboardAuthentication = new KeyboardInteractiveAuthenticationMethod(username);
                keyboardAuthentication.AuthenticationPrompt += (_, e) =>
                {
                    foreach (var prompt in e.Prompts)
                    {
                        prompt.Response = password;
                    }
                };

                var value = new ConnectionInfo(
                    host, port, username, passwordAuthentication, keyboardAuthentication)
                {
                    Timeout = timeout,
                };
                return new OwnedPasswordConnectionInfo(
                    value, passwordAuthentication, keyboardAuthentication);
            }
            catch
            {
                keyboardAuthentication?.Dispose();
                passwordAuthentication?.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _keyboardAuthentication, null)?.Dispose();
            Interlocked.Exchange(ref _passwordAuthentication, null)?.Dispose();
        }
    }

    // ── ITunnelTransport ──────────────────────────────────────────────

    public async Task ForwardConnectionAsync(
        Socket clientSocket, string remoteHost, uint remotePort,
        Func<CancellationToken, ValueTask>? onChannelReady,
        CancellationToken ct)
    {
        var slug = TabSlug;
        SshClient? client;
        lock (_clientLock) { client = _client; }

        var session = client is null ? null : SessionProp.GetValue(client);
        if (session is null)
        {
            // Transport attached but no live session — typical when accept
            // races past disconnect. Record so operators can tell "channel
            // failed because session was gone" from "channel failed on open".
            NetLog.Traffic(NetLogCategory.Tunnel, slug, "channel.skip.no_session",
                new Dictionary<string, object?>
                {
                    ["remote_host"] = remoteHost,
                    ["remote_port"] = (int)remotePort,
                });
            clientSocket.Close();
            return;
        }

        try
        {
            // The whole blocking open+bind runs on a dedicated (non-ThreadPool) thread under
            // the per-tab permit. The permit is acquired before the channel opens and held
            // until Bind() ends, so the cap throttles channel-open round-trips on a stalled
            // link too — and a slow tail can never starve the shared ThreadPool.
            await _forwarding.RunForwardAsync(() =>
            {
                // Create a direct-tcpip channel via reflection (ISession and IChannelDirectTcpip
                // are internal). Created on the dedicated thread so the open round-trip is
                // off-pool as well.
                var channel = CreateChannelMethod.Invoke(session, null)!;
                // Register cancellation to dispose the channel, which interrupts Bind().
                // (Endpoint/data-listener teardown fires this; a normal disconnect instead
                // closes the channel via the SSH client — see the spec's teardown rule.)
                using var registration = ct.Register(() =>
                {
                    try { ((IDisposable)channel).Dispose(); } catch { }
                });
                try
                {
                    // Open(remoteHost, port, forwardedPort, socket).
                    // SSH.NET's Open() subscribes to forwardedPort.Closing, so null would NRE.
                    // NullForwardedPort is a minimal stub that satisfies the contract.
                    ChannelOpenMethod.Invoke(channel, [remoteHost, remotePort, NullForwardedPort.Instance, clientSocket]);
                    NetLog.Traffic(NetLogCategory.Tunnel, slug, "channel.open",
                        new Dictionary<string, object?>
                        {
                            ["remote_host"] = remoteHost,
                            ["remote_port"] = (int)remotePort,
                        });

                    // onChannelReady is null for every current caller; if a future caller
                    // supplies one, run it synchronously here (safe on a dedicated thread).
                    if (onChannelReady is not null)
                        onChannelReady(ct).AsTask().GetAwaiter().GetResult();

                    // Bind() performs synchronous bidirectional copy until either side closes.
                    ChannelBindMethod.Invoke(channel, null);
                    NetLog.Traffic(NetLogCategory.Tunnel, slug, "channel.close",
                        new Dictionary<string, object?>
                        {
                            ["remote_host"] = remoteHost,
                            ["remote_port"] = (int)remotePort,
                        });
                }
                finally
                {
                    try { ((IDisposable)channel).Dispose(); } catch { }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* cancelled while queued / executor stopped */ }
        catch (TargetInvocationException ex) when (ex.InnerException is ObjectDisposedException)
        {
            // Expected when cancellation disposes the channel during Bind().
        }
        catch (ObjectDisposedException)
        {
            // Also expected on cancellation.
        }
        catch (IOException) { } // expected: peer disconnect
        catch (Exception ex)
        {
            // Gap #3: direct-tcpip channel open/bind failures used to be
            // swallowed here with no trace. An operator hitting "SFCS won't
            // connect" had no way to tell if the tunnel never opened, opened
            // and closed, or was never attempted. Log with the unwrapped
            // inner exception so the real SSH.NET error shows up.
            var inner = (ex as TargetInvocationException)?.InnerException ?? ex;
            NetLog.TrafficError(NetLogCategory.Tunnel, slug, "channel.open.fail", inner,
                new Dictionary<string, object?>
                {
                    ["remote_host"] = remoteHost,
                    ["remote_port"] = (int)remotePort,
                });
        }
    }

    public async Task<TunnelStream> OpenForwardStreamAsync(
        string remoteHost, uint remotePort, CancellationToken ct)
    {
        var slug = TabSlug;
        SshClient? client;
        lock (_clientLock) { client = _client; }

        var session = client is null ? null : SessionProp.GetValue(client);
        if (session is null)
        {
            NetLog.TrafficError(NetLogCategory.Tunnel, slug, "channel.open.fail",
                new InvalidOperationException("SSH session is not connected."),
                new Dictionary<string, object?>
                {
                    ["remote_host"] = remoteHost,
                    ["remote_port"] = (int)remotePort,
                    ["api"] = "OpenForwardStream",
                });
            throw new InvalidOperationException("SSH session is not connected.");
        }

        // 1. Create a resource-owning loopback socketpair. Ownership remains local until
        // the completed TunnelStream is constructed; every earlier failure closes it.
        LoopbackForwardResources? resources = await LoopbackForwardResources.CreateAsync(ct);
        try
        {
            // 2. Open the direct-tcpip channel + run Bind() on a dedicated thread under the
            //    per-tab permit. The permit is acquired before open and held through bind, so a
            //    slow/flaky tail's stream connections cannot starve the shared ThreadPool.
            var fs = await _forwarding.RunForwardStreamAsync<object>(
                open: () =>
                {
                    var channel = CreateChannelMethod.Invoke(session, null)!;
                    try
                    {
                        ChannelOpenMethod.Invoke(channel, [remoteHost, remotePort, NullForwardedPort.Instance, resources.BridgeClient.Client]);
                        NetLog.Traffic(NetLogCategory.Tunnel, slug, "channel.open",
                            new Dictionary<string, object?>
                            {
                                ["remote_host"] = remoteHost,
                                ["remote_port"] = (int)remotePort,
                                ["api"] = "OpenForwardStream",
                            });
                        return channel;
                    }
                    catch (Exception ex)
                    {
                        // Gap #3 (second site): IPC path (SftpTransferClient uses this).
                        // Log before rethrow so the failure is visible; dispose the channel
                        // we created. The socketpair is cleaned up by the outer catch.
                        var inner = (ex as TargetInvocationException)?.InnerException ?? ex;
                        NetLog.TrafficError(NetLogCategory.Tunnel, slug, "channel.open.fail", inner,
                            new Dictionary<string, object?>
                            {
                                ["remote_host"] = remoteHost,
                                ["remote_port"] = (int)remotePort,
                                ["api"] = "OpenForwardStream",
                            });
                        try { ((IDisposable)channel).Dispose(); } catch { }
                        throw;
                    }
                },
                bind: channel =>
                {
                    try
                    {
                        ChannelBindMethod.Invoke(channel, null);
                    }
                    catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is ObjectDisposedException)
                    {
                        // Expected when channel is disposed during Bind()
                    }
                    catch (ObjectDisposedException)
                    {
                        // Also expected on disposal
                    }
                },
                ct);

            resources.OwnChannel((IDisposable)fs.Ready);

            // 3. Wrap loopbackClient socket in NetworkStream → becomes Stream
            var callerStream = resources.CallerStream;

            // 4. Package into TunnelStream; Completion is the dedicated-thread bind task.
            var result = new TunnelStream(callerStream, fs.Completion, [resources]);
            resources = null;
            return result;
        }
        finally
        {
            if (resources is not null)
                await resources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Owns the loopback socketpair and, after successful SSH channel creation, the channel.
    /// Creation retains local ownership until the pair is complete; disposal is idempotent.
    /// </summary>
    private sealed class LoopbackForwardResources : IAsyncDisposable, IDisposable
    {
        private System.Net.Sockets.TcpClient? _loopbackClient;
        private System.Net.Sockets.TcpClient? _bridgeClient;
        private IDisposable? _channel;
        private int _disposed;

        private LoopbackForwardResources(
            System.Net.Sockets.TcpClient loopbackClient,
            System.Net.Sockets.TcpClient bridgeClient)
        {
            _loopbackClient = loopbackClient;
            _bridgeClient = bridgeClient;
        }

        internal System.Net.Sockets.TcpClient BridgeClient =>
            _bridgeClient ?? throw new ObjectDisposedException(nameof(LoopbackForwardResources));

        internal Stream CallerStream =>
            (_loopbackClient ?? throw new ObjectDisposedException(nameof(LoopbackForwardResources))).GetStream();

        internal static async Task<LoopbackForwardResources> CreateAsync(CancellationToken ct)
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            System.Net.Sockets.TcpClient? loopbackClient = null;
            System.Net.Sockets.TcpClient? bridgeClient = null;
            try
            {
                listener.Start();
                var loopbackPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                loopbackClient = new System.Net.Sockets.TcpClient();
                await loopbackClient.ConnectAsync(System.Net.IPAddress.Loopback, loopbackPort, ct);
                bridgeClient = await listener.AcceptTcpClientAsync(ct);

                var result = new LoopbackForwardResources(loopbackClient, bridgeClient);
                loopbackClient = null;
                bridgeClient = null;
                return result;
            }
            finally
            {
                bridgeClient?.Dispose();
                loopbackClient?.Dispose();
            }
        }

        internal void OwnChannel(IDisposable channel)
        {
            ArgumentNullException.ThrowIfNull(channel);
            if (_channel is not null)
                throw new InvalidOperationException("The forwarding channel is already owned.");
            _channel = channel;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Interlocked.Exchange(ref _channel, null)?.Dispose(); } catch { }
            try { Interlocked.Exchange(ref _bridgeClient, null)?.Dispose(); } catch { }
            try { Interlocked.Exchange(ref _loopbackClient, null)?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Minimal <see cref="IForwardedPort"/> stub. SSH.NET's ChannelDirectTcpip.Open()
    /// subscribes to <c>IForwardedPort.Closing</c> without a null check, so we provide
    /// a no-op implementation instead of passing null.
    /// </summary>
    private sealed class NullForwardedPort : IForwardedPort
    {
        internal static readonly NullForwardedPort Instance = new();
#pragma warning disable CS0067 // Event exists to satisfy IForwardedPort; never raised.
        public event EventHandler? Closing;
#pragma warning restore CS0067
        private NullForwardedPort() { }
        public void Dispose() { }
    }
}
