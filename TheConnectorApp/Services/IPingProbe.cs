using System.Net.NetworkInformation;

namespace TheConnectorApp.Services;

internal readonly record struct PingProbeReply(IPStatus Status, long RoundtripTime);

internal interface IPingProbe
{
    Task<PingProbeReply?> SendPingAsync(string ip, int timeoutMs, TimeSpan? hardTimeout = null);
    Task<bool> CheckPingAsync(string ip);
    Task<bool> CheckSshPortAsync(string ip, CancellationToken cancellationToken = default);
    Task<bool> CheckRdpPortAsync(string ip, CancellationToken cancellationToken = default);
}

internal sealed class SystemPingProbe : IPingProbe
{
    public async Task<PingProbeReply?> SendPingAsync(
        string ip,
        int timeoutMs,
        TimeSpan? hardTimeout = null)
    {
        using var ping = new Ping();
        var pingTask = ping.SendPingAsync(ip, timeoutMs);
        if (hardTimeout is { } timeout)
        {
            var completed = await Task.WhenAny(pingTask, Task.Delay(timeout));
            if (completed != pingTask) return null;
        }

        var reply = await pingTask;
        return new PingProbeReply(reply.Status, reply.RoundtripTime);
    }

    public Task<bool> CheckPingAsync(string ip) => PingService.CheckPingAsync(ip);
    public Task<bool> CheckSshPortAsync(
        string ip,
        CancellationToken cancellationToken = default) =>
        PingService.CheckSshPortAsync(ip, cancellationToken);

    public Task<bool> CheckRdpPortAsync(
        string ip,
        CancellationToken cancellationToken = default) =>
        PingService.CheckRdpPortAsync(ip, cancellationToken);
}
