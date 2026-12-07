using System.Net;

namespace TheConnectorApp;

internal readonly record struct FleetPingReply(bool Success, long LatencyMs);

internal interface IFleetPingProbe
{
    Task<FleetPingReply> PingAsync(
        IPAddress address,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

internal interface IFleetJitter
{
    TimeSpan Apply(TimeSpan baseDelay);
}
