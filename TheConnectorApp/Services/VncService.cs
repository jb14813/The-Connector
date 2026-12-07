using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;

namespace TheConnectorApp.Services;

/// <summary>
/// Manages the remote VNC server lifecycle: probes readiness via RFB
/// protocol handshake through the SSH tunnel, starts the server if needed.
/// </summary>
internal sealed class VncService
{
    private readonly IVncCommandRunner _sshManager;
    private readonly Func<uint, int, string?, CancellationToken, Task<bool>> _probe;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _stateGate = new();
    private CancellationTokenSource? _ensureCts;
    private int _generation;
    private const int ConnectTimeoutMs = 3000;
    private const int ReadTimeoutMs = 2000;
    private const int PollDelayMs = 500;
    private const int MaxPollAttempts = 20;

    public bool IsReady { get; private set; }
    public event Action? ReadyChanged;

    public VncService(SshConnectionManager sshManager)
        : this(sshManager, null, null)
    {
    }

    internal VncService(
        IVncCommandRunner sshManager,
        Func<uint, int, string?, CancellationToken, Task<bool>>? probe,
        Func<TimeSpan, CancellationToken, Task>? delay)
    {
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
        _probe = probe ?? IsVncRespondingAsync;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Ensures the VNC server on display :1 is running and accepting connections.
    /// Probes via local TCP handshake through the SSH tunnel (port 5901).
    /// Sets <see cref="IsReady"/> and raises <see cref="ReadyChanged"/> on completion.
    /// </summary>
    /// <param name="listenOnNetwork">
    /// 2026-09-11 (v8.0.1): true for a copy station. Its VNC button connects
    /// straight to the station on 5901 instead of through the tunnel, so a
    /// server this starts must listen on the network, not only on the host.
    /// </param>
    public async Task EnsureVncServerAsync(uint vncPort, CancellationToken ct = default, bool listenOnNetwork = false)
    {
        ct.ThrowIfCancellationRequested();
        var (generation, operationCts) = BeginEnsure(ct);
        var operationToken = operationCts.Token;
        var slug = _sshManager.TabSlug;

        try
        {
            NetLog.Info(NetLogCategory.Vnc, slug, "warmup.start",
                fields: new Dictionary<string, object?> { ["local_port"] = (int)vncPort });

            // Fast path: VNC already responding through tunnel.
            var alreadyResponding = await _probe(vncPort, 0, slug, operationToken);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(generation))
                return;

            if (alreadyResponding)
            {
                NetLog.Info(NetLogCategory.Vnc, slug, "warmup.ready",
                    "VNC already responding — fast path",
                    fields: new Dictionary<string, object?> { ["attempt"] = 0 });
                TrySetReady(generation, true);
                return;
            }

            // VNC not responding — start the server. A tail's viewer comes in
            // through the SSH tunnel, so its server listens only on the host.
            // 2026-09-11 (v8.0.1): a copy station's VNC button connects straight
            // to the station, which such a server refuses, so a copy station
            // starts plain `vncserver :1`, which listens on the network.
            const string startPath = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin; ";
            var startCmd = startPath + (listenOnNetwork ? "vncserver :1" : "vncserver -localhost yes :1");
            NetLog.Info(NetLogCategory.Vnc, slug, "warmup.command",
                "issuing vncserver start command",
                fields: new Dictionary<string, object?> { ["cmd"] = startCmd });

            ct.ThrowIfCancellationRequested();
            var startTask = TryRunStartCommand(generation, startCmd, operationToken);
            if (startTask is null)
                return;

            var (startOk, startError, startOutput) = await startTask;
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(generation))
                return;

            // Gap #4 (part 1): log the vncserver command's full outcome. Previously
            // only a single AssistantLogger.Error line fired on non-zero-with-error,
            // and stdout / zero-exit-code paths were silent. Now surface all three —
            // ok/stdout/stderr — so an operator can see "vncserver said already
            // running" vs "vncserver said permission denied" vs "vncserver hung".
            NetLog.Info(NetLogCategory.Vnc, slug, "warmup.command.result",
                fields: new Dictionary<string, object?>
                {
                    ["ok"] = startOk,
                    ["stdout"] = string.IsNullOrWhiteSpace(startOutput) ? null : startOutput.Trim(),
                    ["stderr"] = string.IsNullOrWhiteSpace(startError) ? null : startError.Trim(),
                });

            if (!startOk && !string.IsNullOrWhiteSpace(startError))
            {
                // Command definitively failed (e.g., vncserver not installed, permission denied).
                // Still poll briefly in case the server started despite a non-zero exit code
                // (some vncserver implementations return non-zero on "already running").
                NetLog.Warn(NetLogCategory.Vnc, slug, "warmup.command.nonzero",
                    $"vncserver start command returned non-zero: {startError.Trim()}");
            }

            // Poll until RFB greeting arrives.
            for (int i = 0; i < MaxPollAttempts; i++)
            {
                ct.ThrowIfCancellationRequested();
                await _delay(TimeSpan.FromMilliseconds(PollDelayMs), operationToken);
                ct.ThrowIfCancellationRequested();
                if (!IsCurrent(generation))
                    return;

                bool responded = await _probe(vncPort, i + 1, slug, operationToken);
                ct.ThrowIfCancellationRequested();
                if (!IsCurrent(generation))
                    return;

                if (responded)
                {
                    NetLog.Info(NetLogCategory.Vnc, slug, "warmup.ready",
                        "RFB greeting received",
                        fields: new Dictionary<string, object?> { ["attempt"] = i + 1 });
                    TrySetReady(generation, true);
                    return;
                }
            }

            if (!IsCurrent(generation))
                return;

            var msg = !string.IsNullOrWhiteSpace(startError)
                ? startError
                : "VNC server did not become ready (no RFB greeting after 10s).";
            NetLog.Error(NetLogCategory.Vnc, slug, "warmup.fail",
                $"VNC startup failed: {msg}",
                fields: new Dictionary<string, object?>
                {
                    ["local_port"] = (int)vncPort,
                    ["attempts"] = MaxPollAttempts,
                });
            TrySetReady(generation, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!IsCurrent(generation))
        {
            // Reset or a newer ensure invalidated this operation.
        }
        finally
        {
            CompleteEnsure(generation, operationCts);
        }
    }

    /// <summary>
    /// Probes 127.0.0.1:5901 (through the SSH tunnel) for the VNC RFB protocol greeting.
    /// Returns true if the server sends a valid "RFB " prefix within the timeout.
    /// </summary>
    public Task<bool> IsVncRespondingAsync(uint vncPort, CancellationToken ct = default) =>
        IsVncRespondingAsync(vncPort, attempt: 0, slug: _sshManager.TabSlug, ct);

    private async Task<bool> IsVncRespondingAsync(
        uint vncPort,
        int attempt,
        string? slug,
        CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeoutMs);
            await tcp.ConnectAsync("127.0.0.1", (int)vncPort, connectCts.Token);

            tcp.ReceiveTimeout = ReadTimeoutMs;
            var stream = tcp.GetStream();
            var buffer = new byte[12];
            int totalRead = 0;

            // Read up to 12 bytes (RFB greeting is exactly "RFB xxx.yyy\n").
            while (totalRead < buffer.Length)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(ReadTimeoutMs);
                int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), readCts.Token);
                if (read == 0) break; // Connection closed.
                totalRead += read;
                // We only need the first 4 bytes to confirm "RFB ".
                if (totalRead >= 4) break;
            }

            var prefix = Encoding.ASCII.GetString(buffer, 0, Math.Min(totalRead, 4));
            bool isRfb = prefix == "RFB ";
            // Gap #4 (part 2): log the handshake bytes. Previously RFB greeting
            // was only checked in code with no log, so "VNC startup failed" gave
            // no indication whether the TCP connect worked, bytes came back, or
            // the bytes didn't look like RFB. Now every probe attempt emits a
            // traffic record with the bytes (or lack thereof) and the decision.
            NetLog.Traffic(NetLogCategory.Vnc, slug, "rfb.greeting",
                new Dictionary<string, object?>
                {
                    ["local_port"] = (int)vncPort,
                    ["attempt"] = attempt,
                    ["bytes_read"] = totalRead,
                    ["prefix"] = prefix,
                    ["is_rfb"] = isRfb,
                });
            return isRfb;
        }
        catch (OperationCanceledException ex)
        {
            ct.ThrowIfCancellationRequested();
            NetLog.Traffic(NetLogCategory.Vnc, slug, "rfb.timeout",
                new Dictionary<string, object?>
                {
                    ["local_port"] = (int)vncPort,
                    ["attempt"] = attempt,
                    ["stage"] = ex.Message,
                });
            return false; // Connect or read timed out.
        }
        catch (SocketException ex)
        {
            NetLog.Traffic(NetLogCategory.Vnc, slug, "rfb.refused",
                new Dictionary<string, object?>
                {
                    ["local_port"] = (int)vncPort,
                    ["attempt"] = attempt,
                    ["socket_error"] = ex.SocketErrorCode.ToString(),
                });
            return false; // Connection refused — VNC not running.
        }
        catch (IOException ex)
        {
            NetLog.Traffic(NetLogCategory.Vnc, slug, "rfb.reset",
                new Dictionary<string, object?>
                {
                    ["local_port"] = (int)vncPort,
                    ["attempt"] = attempt,
                    ["io_error"] = ex.Message,
                });
            return false; // Connection reset during read.
        }
    }

    /// <summary>
    /// Resets VNC readiness state. Call on SSH disconnect.
    /// </summary>
    public void Reset()
    {
        bool changed;
        CancellationTokenSource? previousEnsure;
        lock (_stateGate)
        {
            _generation++;
            previousEnsure = _ensureCts;
            _ensureCts = null;
            changed = IsReady;
            IsReady = false;
        }

        CancelEnsure(previousEnsure);

        if (changed)
            ReadyChanged?.Invoke();
    }

    private (int Generation, CancellationTokenSource Source) BeginEnsure(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationTokenSource? previousEnsure;
        int generation;
        lock (_stateGate)
        {
            generation = ++_generation;
            previousEnsure = _ensureCts;
            _ensureCts = source;
        }

        CancelEnsure(previousEnsure);
        return (generation, source);
    }

    private bool IsCurrent(int generation)
    {
        lock (_stateGate)
            return _generation == generation;
    }

    private bool TrySetReady(int generation, bool ready)
    {
        bool changed;
        lock (_stateGate)
        {
            if (_generation != generation)
                return false;

            changed = IsReady != ready;
            IsReady = ready;
        }

        if (changed)
            ReadyChanged?.Invoke();

        return true;
    }

    private Task<(bool Success, string Error, string Output)>? TryRunStartCommand(
        int generation,
        string command,
        CancellationToken ct)
    {
        lock (_stateGate)
        {
            if (_generation != generation || ct.IsCancellationRequested)
                return null;

            return _sshManager.RunCommandAsync(command, ct: ct);
        }
    }

    private void CompleteEnsure(int generation, CancellationTokenSource source)
    {
        lock (_stateGate)
        {
            if (_generation == generation && ReferenceEquals(_ensureCts, source))
                _ensureCts = null;
        }

        source.Dispose();
    }

    private static void CancelEnsure(CancellationTokenSource? source)
    {
        if (source is null)
            return;

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The superseded operation completed and disposed its source first.
        }
    }
}
