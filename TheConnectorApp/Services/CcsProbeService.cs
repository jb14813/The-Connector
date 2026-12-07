using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;

namespace TheConnectorApp.Services;

/// <summary>
/// Probes CCS SFTP and FTP ports to determine availability.
/// Thread-safe: all property mutations happen on the caller's context.
/// </summary>
internal sealed class CcsProbeService
{

    /// <summary>Whether the CCS SFTP port responded with an SSH banner.</summary>
    public bool SftpAvailable { get; internal set; }

    /// <summary>
    /// Whether the CCS FTP fallback responded during discovery while SFTP was unavailable.
    /// False while SFTP is available means the fallback is not currently verified.
    /// </summary>
    public bool FtpAvailable { get; internal set; }

    /// <summary>
    /// Resets both availability flags to false.
    /// Call when the SSH tunnel is torn down.
    /// </summary>
    public void Reset()
    {
        SftpAvailable = false;
        FtpAvailable = false;
    }

    /// <summary>
    /// Probes the preferred CCS protocol and its fallback as needed, then updates
    /// <see cref="SftpAvailable"/> / <see cref="FtpAvailable"/>.
    /// </summary>
    /// <param name="isTunnelConnected">
    /// Pass the current SSH tunnel status; if false the flags are simply cleared.
    /// </param>
    public async Task RefreshAvailabilityAsync(TunnelPorts ports, bool isTunnelConnected, string? tabSlug = null)
    {
        if (!isTunnelConnected)
        {
            Reset();
            return;
        }

        var availability = await ProbeAvailabilityAsync(ports, SftpAvailable, tabSlug);
        ApplyAvailability(ports, availability.SftpAvailable, availability.FtpAvailable, tabSlug);
    }

    internal async Task<(bool SftpAvailable, bool FtpAvailable)> ProbeAvailabilityAsync(
        TunnelPorts ports,
        bool sftpWasAvailable,
        string? tabSlug = null,
        CancellationToken cancellationToken = default)
    {
        if (sftpWasAvailable)
        {
            var primaryAvailable = await ProbeSftpAsync(
                ports.CcsSftpPort, 2500, tabSlug, cancellationToken);
            return (primaryAvailable, FtpAvailable: false);
        }

        var sftpTask = ProbeSftpAsync(
            ports.CcsSftpPort, 2500, tabSlug, cancellationToken);
        var ftpTask = ProbeFtpAsync(
            ports.CcsFtpPort, 2500, tabSlug, cancellationToken);
        await Task.WhenAll(sftpTask, ftpTask);

        var sftpAvailable = await sftpTask;
        var ftpAvailable = await ftpTask;
        return sftpAvailable
            ? (SftpAvailable: true, FtpAvailable: false)
            : (SftpAvailable: false, FtpAvailable: ftpAvailable);
    }

    internal void ApplyAvailability(
        TunnelPorts ports,
        bool sftpAvailable,
        bool ftpAvailable,
        string? tabSlug = null)
    {
        var prevSftp = SftpAvailable;
        var prevFtp = FtpAvailable;

        SftpAvailable = sftpAvailable;
        FtpAvailable = ftpAvailable;

        // Only log when either flag actually changed — a stable probe cycle
        // doesn't need to spam the messages log. The traffic log already has
        // the per-port probe detail on every cycle (gap #5 closure).
        if (SftpAvailable != prevSftp || FtpAvailable != prevFtp)
        {
            NetLog.Info(NetLogCategory.Ccs, tabSlug, "availability.change",
                fields: new Dictionary<string, object?>
                {
                    ["sftp"] = SftpAvailable,
                    ["ftp"] = FtpAvailable,
                    ["sftp_port"] = (int)ports.CcsSftpPort,
                    ["ftp_port"] = (int)ports.CcsFtpPort,
                });
        }
    }

    /// <summary>Probe the CCS SFTP port for an SSH banner.</summary>
    public Task<bool> ProbeSftpAsync(
        uint port,
        int timeoutMs,
        string? tabSlug = null,
        CancellationToken cancellationToken = default)
    {
        return ProbeTcpBannerAsync(
            "127.0.0.1", (int)port, timeoutMs,
            banner => banner.StartsWith("SSH-", StringComparison.Ordinal),
            tabSlug, "sftp", cancellationToken);
    }

    /// <summary>Probe the CCS FTP port for a 220 greeting.</summary>
    public Task<bool> ProbeFtpAsync(
        uint port,
        int timeoutMs,
        string? tabSlug = null,
        CancellationToken cancellationToken = default)
    {
        return ProbeTcpBannerAsync(
            "127.0.0.1", (int)port, timeoutMs,
            IsFtpBanner,
            tabSlug, "ftp", cancellationToken);
    }

    internal static bool IsFtpBanner(string banner) =>
        banner.Length > 3
        && banner.StartsWith("220", StringComparison.Ordinal)
        && banner[3] is ' ' or '-';

    // ── static TCP helpers ─────────────────────────────────────────────

    /// <summary>
    /// Connects to <paramref name="host"/>:<paramref name="port"/>, reads a banner line,
    /// and returns true when <paramref name="validate"/> accepts the text.
    /// </summary>
    internal static async Task<bool> ProbeTcpBannerAsync(
        string host, int port, int timeoutMs, Func<string, bool> validate,
        string? tabSlug = null, string? probeKind = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            using var stream = client.GetStream();

            var (text, bytesRead) = await ReadBannerAsync(stream, cts.Token);
            if (bytesRead <= 0)
            {
                // Gap #5 (part 1): connection succeeded but remote closed before
                // sending a banner. Previously silent — caller just saw "false".
                NetLog.Traffic(NetLogCategory.Ccs, tabSlug, "probe.port",
                    new Dictionary<string, object?>
                    {
                        ["kind"] = probeKind,
                        ["port"] = port,
                        ["result"] = "empty",
                    });
                return false;
            }
            var matched = validate(text);
            NetLog.Traffic(NetLogCategory.Ccs, tabSlug, "probe.port",
                new Dictionary<string, object?>
                {
                    ["kind"] = probeKind,
                    ["port"] = port,
                    ["bytes"] = bytesRead,
                    // Trim the banner to its first line so we don't dump a blob
                    // into the log. 80 chars is more than enough to tell SSH-
                    // and 220 apart and keep the record scannable.
                    ["banner"] = Truncate(text.Split('\r', '\n')[0], 80),
                    ["result"] = matched ? "match" : "nomatch",
                });
            return matched;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            // Gap #5 (part 2): previously every exception (timeout, refused,
            // reset, ANY) collapsed to "return false" with zero logging. An
            // operator staring at "CCS unavailable" had no way to tell whether
            // the port timed out, was refused, or hit a different error.
            NetLog.Traffic(NetLogCategory.Ccs, tabSlug, "probe.port",
                new Dictionary<string, object?>
                {
                    ["kind"] = probeKind,
                    ["port"] = port,
                    ["result"] = "error",
                    ["ex_type"] = ex.GetType().Name,
                    ["ex_msg"] = ex.Message,
                });
            return false;
        }
    }

    internal static async Task<(string Text, int BytesRead)> ReadBannerAsync(
        Stream stream,
        CancellationToken ct)
    {
        var buffer = new byte[256];
        var totalBytesRead = 0;

        // Both supported protocols need four bytes to identify their banner:
        // "SSH-" or the FTP reply code plus its space/hyphen separator.
        while (totalBytesRead < 4)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(totalBytesRead), ct);
            if (bytesRead <= 0)
            {
                break;
            }

            totalBytesRead += bytesRead;
        }

        return (
            Encoding.ASCII.GetString(buffer, 0, totalBytesRead),
            totalBytesRead);
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s.Substring(0, max);
}
