using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace TheConnectorApp.Tests.Services;

[Collection("PortBinding")]
public sealed class SshConnectionManagerDisconnectedTests
{
    [Fact(Timeout = 10_000)]
    public async Task RunCommandAsync_WhenDisconnected_ReturnsNotConnectedWithoutOutput()
    {
        using var manager = new SshConnectionManager();

        var result = await manager.RunCommandAsync("uname -a");

        Assert.False(result.Success);
        Assert.Equal("Not connected.", result.Error);
        Assert.Empty(result.Output);
    }

    [Fact(Timeout = 10_000)]
    public async Task RunCommandAsync_PreCanceledToken_ThrowsWithCallerToken()
    {
        using var manager = new SshConnectionManager();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            () => manager.RunCommandAsync("uname -a", ct: cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact(Timeout = 10_000)]
    public async Task OpenForwardStreamAsync_WhenDisconnected_ReturnsExplicitNotConnectedError()
    {
        using var manager = new SshConnectionManager();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.OpenForwardStreamAsync("sfcs", 9443, CancellationToken.None));

        Assert.Equal("SSH session is not connected.", error.Message);
    }

    [Fact(Timeout = 10_000)]
    public async Task ForwardConnectionAsync_WhenDisconnected_ClosesSocketWithoutSignallingReady()
    {
        using var manager = new SshConnectionManager();
        var listener = new TcpListener(IPAddress.Loopback, 0);

        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var setupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var peer = new TcpClient();
            await peer.ConnectAsync(IPAddress.Loopback, port, setupTimeout.Token);
            using var accepted = await listener.AcceptTcpClientAsync(setupTimeout.Token);
            var readyCalls = 0;
            using var forwardTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            await manager.ForwardConnectionAsync(
                accepted.Client,
                "sfcs",
                9443,
                _ =>
                {
                    Interlocked.Increment(ref readyCalls);
                    return ValueTask.CompletedTask;
                },
                forwardTimeout.Token);

            Assert.Equal(0, Volatile.Read(ref readyCalls));
            using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var bytesRead = await peer.GetStream().ReadAsync(new byte[1], readTimeout.Token);
            Assert.Equal(0, bytesRead);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task DisconnectOperations_WhenAlreadyDisconnected_AreIdempotentAndSynchronous()
    {
        using var manager = new SshConnectionManager();

        manager.Disconnect();
        var backgroundDisconnect = manager.DisconnectInBackgroundAsync();

        Assert.True(backgroundDisconnect.IsCompletedSuccessfully);
        await backgroundDisconnect;
        Assert.False(manager.IsConnected);
    }
}
