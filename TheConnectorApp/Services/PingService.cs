using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TheConnectorApp.Services;

internal static class PingService
{
    public static async Task<bool> CheckPingAsync(string ip)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, 1000);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    public static Task<bool> CheckSshPortAsync(
        string ip,
        CancellationToken cancellationToken = default) =>
        CheckPortAsync(
            ip,
            NetworkConstants.SshPort,
            TimeSpan.FromSeconds(2),
            cancellationToken);

    public static Task<bool> CheckRdpPortAsync(
        string ip,
        CancellationToken cancellationToken = default) =>
        CheckPortAsync(
            ip,
            NetworkConstants.RdpPort,
            TimeSpan.FromSeconds(2),
            cancellationToken);

    internal static async Task<bool> CheckPortAsync(
        string ip,
        int port,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutSource = new CancellationTokenSource(timeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);
            using var client = new TcpClient();
            await client.ConnectAsync(ip, port, linkedSource.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
