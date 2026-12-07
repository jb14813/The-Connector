using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

[Collection("PortBinding")]
public sealed class CcsProbeServiceTests
{
    [Fact(Timeout = 10_000)]
    public async Task ProbeSftpAsync_SshBanner_ReturnsTrue()
    {
        await using var server = StartSingleResponseServer("SSH-2.0-test-server\r\n");
        var service = new CcsProbeService();

        var result = await service.ProbeSftpAsync((uint)server.Port, 1_000);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeSftpAsync_LowercasePseudoBanner_ReturnsFalse()
    {
        await using var server = StartSingleResponseServer("ssh-2.0-not-ssh\r\n");
        var service = new CcsProbeService();

        var result = await service.ProbeSftpAsync((uint)server.Port, 1_000);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
    }

    [Theory(Timeout = 10_000)]
    [InlineData("220 Service ready\r\n")]
    [InlineData("220-Service ready\r\n")]
    public async Task ProbeFtpAsync_Valid220Greeting_ReturnsTrue(string banner)
    {
        await using var server = StartSingleResponseServer(banner);
        var service = new CcsProbeService();

        var result = await service.ProbeFtpAsync((uint)server.Port, 1_000);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeFtpAsync_ErrorBannerMentioning220_ReturnsFalse()
    {
        await using var server = StartSingleResponseServer(
            "421 Service not available; retry after 220 seconds\r\n");
        var service = new CcsProbeService();

        var result = await service.ProbeFtpAsync((uint)server.Port, 1_000);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeFtpAsync_FourDigit220Prefix_ReturnsFalse()
    {
        await using var server = StartSingleResponseServer("2200 Not an FTP reply code\r\n");
        var service = new CcsProbeService();

        var result = await service.ProbeFtpAsync((uint)server.Port, 1_000);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
    }

    [Fact]
    public void IsFtpBanner_ThreeByteCodeWithoutSeparator_ReturnsFalse()
    {
        Assert.False(CcsProbeService.IsFtpBanner("220"));
    }

    [Fact]
    public async Task ReadBannerAsync_ThreeByteFirstRead_AccumulatesDelimiter()
    {
        using var stream = new ChunkedReadStream("220", " Service ready\r\n");

        var (text, bytesRead) = await CcsProbeService.ReadBannerAsync(
            stream,
            CancellationToken.None);

        Assert.Equal("220 Service ready\r\n", text);
        Assert.Equal(19, bytesRead);
        Assert.Equal(2, stream.ReadCalls);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeSftpAsync_NonSshBanner_ReturnsFalse()
    {
        await using var server = StartSingleResponseServer("HTTP/1.1 200 OK\r\n");
        var service = new CcsProbeService();

        var result = await service.ProbeSftpAsync((uint)server.Port, 1_000);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeTcpBannerAsync_EmptyResponse_ReturnsFalse()
    {
        await using var server = StartSingleResponseServer(string.Empty);

        var result = await CcsProbeService.ProbeTcpBannerAsync(
            IPAddress.Loopback.ToString(),
            server.Port,
            1_000,
            _ => true);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeTcpBannerAsync_BoundNonListeningPort_ReturnsFalse()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;

        var result = await CcsProbeService.ProbeTcpBannerAsync(
            IPAddress.Loopback.ToString(),
            port,
            100,
            _ => true);

        Assert.False(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task RefreshAvailabilityAsync_Disconnected_ResetsBothFlags()
    {
        await using var sftpServer = StartSingleResponseServer("SSH-2.0-test-server\r\n");
        await using var ftpServer = StartSingleResponseServer("220 Service ready\r\n");
        var service = new CcsProbeService
        {
            SftpAvailable = true,
            FtpAvailable = true,
        };
        var ports = new TunnelPorts(
            VncPort: 0,
            SfcsHost: string.Empty,
            SfcsPort: 0,
            Http8080Port: 0,
            CcsSftpPort: (uint)sftpServer.Port,
            CcsFtpPort: (uint)ftpServer.Port);

        await service.RefreshAvailabilityAsync(ports, isTunnelConnected: false);

        Assert.False(service.SftpAvailable);
        Assert.False(service.FtpAvailable);
        Assert.False(sftpServer.Completion.IsCompleted,
            "A disconnected refresh must not contact the SFTP endpoint.");
        Assert.False(ftpServer.Completion.IsCompleted,
            "A disconnected refresh must not contact the FTP endpoint.");
    }

    [Fact(Timeout = 10_000)]
    public async Task RefreshAvailabilityAsync_Discovery_BothAvailable_PrefersSftp()
    {
        await using var sftpServer = StartSingleResponseServer("SSH-2.0-test-server\r\n");
        await using var ftpServer = StartSingleResponseServer("220 Service ready\r\n");
        var service = new CcsProbeService();

        await service.RefreshAvailabilityAsync(
            ProbePorts(sftpServer.Port, ftpServer.Port),
            isTunnelConnected: true);
        await Task.WhenAll(sftpServer.Completion, ftpServer.Completion)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(service.SftpAvailable);
        Assert.False(service.FtpAvailable);
    }

    [Fact(Timeout = 10_000)]
    public async Task RefreshAvailabilityAsync_PrimaryHealthy_DoesNotContactFtp()
    {
        await using var sftpServer = StartSingleResponseServer("SSH-2.0-test-server\r\n");
        await using var ftpServer = StartSingleResponseServer("220 Service ready\r\n");
        var service = new CcsProbeService { SftpAvailable = true };

        await service.RefreshAvailabilityAsync(
            ProbePorts(sftpServer.Port, ftpServer.Port),
            isTunnelConnected: true);
        await sftpServer.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(service.SftpAvailable);
        Assert.False(service.FtpAvailable);
        Assert.False(ftpServer.Completion.IsCompleted,
            "Steady SFTP availability must not open the FTP fallback.");
    }

    [Fact(Timeout = 10_000)]
    public async Task RefreshAvailabilityAsync_PrimaryFailure_DefersFtpUntilDiscoveryRefresh()
    {
        await using var failedSftp = StartSingleResponseServer("HTTP/1.1 200 OK\r\n");
        await using var deferredFtp = StartSingleResponseServer("220 Service ready\r\n");
        var service = new CcsProbeService { SftpAvailable = true };

        await service.RefreshAvailabilityAsync(
            ProbePorts(failedSftp.Port, deferredFtp.Port),
            isTunnelConnected: true);
        await failedSftp.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(service.SftpAvailable);
        Assert.False(service.FtpAvailable);
        Assert.False(deferredFtp.Completion.IsCompleted,
            "A primary-state failure re-enters discovery on the next refresh.");

        await using var discoverySftp = StartSingleResponseServer("HTTP/1.1 200 OK\r\n");
        await using var discoveryFtp = StartSingleResponseServer("220 Service ready\r\n");
        await service.RefreshAvailabilityAsync(
            ProbePorts(discoverySftp.Port, discoveryFtp.Port),
            isTunnelConnected: true);
        await Task.WhenAll(discoverySftp.Completion, discoveryFtp.Completion)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(service.SftpAvailable);
        Assert.True(service.FtpAvailable);
    }

    [Fact(Timeout = 10_000)]
    public async Task RefreshAvailabilityAsync_FtpOnly_RemainsDiscoveryAndPromotesLaterSftp()
    {
        var service = new CcsProbeService();
        await using (var initialSftp = StartSingleResponseServer("HTTP/1.1 200 OK\r\n"))
        await using (var initialFtp = StartSingleResponseServer("220 Service ready\r\n"))
        {
            await service.RefreshAvailabilityAsync(
                ProbePorts(initialSftp.Port, initialFtp.Port),
                isTunnelConnected: true);
            await Task.WhenAll(initialSftp.Completion, initialFtp.Completion)
                .WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(service.SftpAvailable);
            Assert.True(service.FtpAvailable);
        }

        await using var recoveredSftp = StartSingleResponseServer("SSH-2.0-test-server\r\n");
        await using var fallbackFtp = StartSingleResponseServer("220 Service ready\r\n");
        await service.RefreshAvailabilityAsync(
            ProbePorts(recoveredSftp.Port, fallbackFtp.Port),
            isTunnelConnected: true);
        await Task.WhenAll(recoveredSftp.Completion, fallbackFtp.Completion)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(service.SftpAvailable);
        Assert.False(service.FtpAvailable);
    }

    [Fact(Timeout = 10_000)]
    public async Task RefreshAvailabilityAsync_BothUnavailable_RetriesBothOnNextRefresh()
    {
        var service = new CcsProbeService();
        await using (var initialSftp = StartSingleResponseServer("HTTP/1.1 200 OK\r\n"))
        await using (var initialFtp = StartSingleResponseServer("HTTP/1.1 200 OK\r\n"))
        {
            await service.RefreshAvailabilityAsync(
                ProbePorts(initialSftp.Port, initialFtp.Port),
                isTunnelConnected: true);
            await Task.WhenAll(initialSftp.Completion, initialFtp.Completion)
                .WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(service.SftpAvailable);
            Assert.False(service.FtpAvailable);
        }

        await using var retrySftp = StartSingleResponseServer("HTTP/1.1 200 OK\r\n");
        await using var retryFtp = StartSingleResponseServer("220 Service ready\r\n");
        await service.RefreshAvailabilityAsync(
            ProbePorts(retrySftp.Port, retryFtp.Port),
            isTunnelConnected: true);
        await Task.WhenAll(retrySftp.Completion, retryFtp.Completion)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(service.SftpAvailable);
        Assert.True(service.FtpAvailable);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeAvailabilityAsync_SessionCancelled_CompletesWithoutFallbackState()
    {
        await using var sftp = StartBlockingResponseServer();
        await using var ftp = StartBlockingResponseServer();
        using var sessionCts = new CancellationTokenSource();
        var service = new CcsProbeService();

        var probe = service.ProbeAvailabilityAsync(
            ProbePorts(sftp.Port, ftp.Port),
            sftpWasAvailable: false,
            cancellationToken: sessionCts.Token);

        await Task.WhenAll(sftp.Accepted, ftp.Accepted)
            .WaitAsync(TimeSpan.FromSeconds(3));
        sessionCts.Cancel();

        Assert.Equal(
            (SftpAvailable: false, FtpAvailable: false),
            await probe.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeSftpAsync_ProbeTimeout_ReturnsFalse()
    {
        await using var server = StartBlockingResponseServer();
        var service = new CcsProbeService();

        var result = await service.ProbeSftpAsync((uint)server.Port, 100);

        Assert.False(result);
    }

    private static TunnelPorts ProbePorts(int sftpPort, int ftpPort) => new(
        VncPort: 0,
        SfcsHost: string.Empty,
        SfcsPort: 0,
        Http8080Port: 0,
        CcsSftpPort: checked((uint)sftpPort),
        CcsFtpPort: checked((uint)ftpPort));

    private static SingleResponseServer StartSingleResponseServer(string response)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var responseBytes = Encoding.ASCII.GetBytes(response);

            async Task ServeAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                if (responseBytes.Length > 0)
                {
                    await client.GetStream().WriteAsync(responseBytes, timeout.Token);
                }
            }

            return new SingleResponseServer(listener, port, ServeAsync());
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    private static BlockingResponseServer StartBlockingResponseServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var stopCts = new CancellationTokenSource();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            async Task ServeAsync()
            {
                using var client = await listener.AcceptTcpClientAsync(stopCts.Token);
                accepted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
            }

            return new BlockingResponseServer(listener, stopCts, port, accepted.Task, ServeAsync());
        }
        catch
        {
            stopCts.Cancel();
            stopCts.Dispose();
            listener.Stop();
            throw;
        }
    }

    private sealed record SingleResponseServer(
        TcpListener Listener,
        int Port,
        Task Completion) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Listener.Stop();
            try
            {
                await Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The fixture's bounded accept/write deadline expired during cleanup.
            }
            catch (SocketException)
            {
                // Stopping the listener aborts a pending accept on Windows.
            }
            catch (ObjectDisposedException)
            {
                // The listener was stopped before the accept completed.
            }
        }
    }

    private sealed record BlockingResponseServer(
        TcpListener Listener,
        CancellationTokenSource StopCts,
        int Port,
        Task Accepted,
        Task Completion) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            StopCts.Cancel();
            Listener.Stop();
            try
            {
                await Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Fixture teardown releases the accepted connection.
            }
            catch (SocketException)
            {
                // Stopping the listener aborts a pending accept on Windows.
            }
            catch (ObjectDisposedException)
            {
                // The listener was stopped before the accept completed.
            }
            finally
            {
                StopCts.Dispose();
            }
        }
    }

    private sealed class ChunkedReadStream(params string[] chunks) : Stream
    {
        private int _nextChunk;

        public int ReadCalls { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;

            if (_nextChunk >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            var chunk = Encoding.ASCII.GetBytes(chunks[_nextChunk++]);
            if (chunk.Length > buffer.Length)
            {
                throw new InvalidOperationException("Test chunk exceeds the requested read buffer.");
            }

            chunk.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(chunk.Length);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
