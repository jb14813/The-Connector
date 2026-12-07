using System.Net;
using System.Net.NetworkInformation;

namespace TheConnectorApp;

internal sealed class SystemFleetPingProbe : IFleetPingProbe
{
    public async Task<FleetPingReply> PingAsync(
        IPAddress address,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(
            address,
            timeout,
            buffer: null,
            options: null,
            cancellationToken).ConfigureAwait(false);
        return new FleetPingReply(reply.Status == IPStatus.Success, reply.RoundtripTime);
    }
}

internal sealed class RandomFleetJitter : IFleetJitter
{
    private const double MaximumFraction = 0.12;

    public TimeSpan Apply(TimeSpan baseDelay)
    {
        double factor = 1d + ((Random.Shared.NextDouble() * 2d - 1d) * MaximumFraction);
        return TimeSpan.FromTicks((long)Math.Round(baseDelay.Ticks * factor));
    }
}
