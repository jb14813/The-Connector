using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

[Collection("PortBinding")]
public sealed class PingServiceTests
{
    [Fact]
    public async Task CheckPingAsync_Loopback_ReturnsTrue()
    {
        var result = await PingService.CheckPingAsync(IPAddress.Loopback.ToString());

        Assert.True(result);
    }

    [Fact]
    public async Task CheckPingAsync_EmptyAddress_ReturnsFalse()
    {
        var result = await PingService.CheckPingAsync(string.Empty);

        Assert.False(result);
    }

    [Fact]
    public async Task CheckPortAsync_OpenLoopbackPort_ReturnsTrue()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var result = await PingService.CheckPortAsync(
                IPAddress.Loopback.ToString(), port, TimeSpan.FromSeconds(1));

            Assert.True(result);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task CheckPortAsync_BoundNonListeningPort_ReturnsFalse()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;

        var result = await PingService.CheckPortAsync(
            IPAddress.Loopback.ToString(), port, TimeSpan.FromMilliseconds(100));

        Assert.False(result);
    }

    [Fact(Timeout = 5_000)]
    public async Task CheckPortAsync_AlreadyCanceledCaller_ReturnsFalse()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        bool result = await PingService.CheckPortAsync(
            "192.0.2.200",
            NetworkConstants.SshPort,
            TimeSpan.FromMinutes(1),
            caller.Token);

        Assert.False(result);
    }

    [Fact]
    public async Task PublicPortChecks_EmptyAddress_ReturnFalse()
    {
        var sshResult = await PingService.CheckSshPortAsync(string.Empty);
        var rdpResult = await PingService.CheckRdpPortAsync(string.Empty);

        Assert.False(sshResult);
        Assert.False(rdpResult);
    }
}
