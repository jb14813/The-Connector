using System.Net.Sockets;

namespace TheConnectorApp;

internal interface ITunnelTransport
{
    Task<TunnelStream> OpenForwardStreamAsync(
        string remoteHost, uint remotePort, CancellationToken ct);

    Task ForwardConnectionAsync(
        Socket clientSocket, string remoteHost, uint remotePort,
        Func<CancellationToken, ValueTask>? onChannelReady,
        CancellationToken ct);
}
