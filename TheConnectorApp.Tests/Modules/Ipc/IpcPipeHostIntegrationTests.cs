using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class IpcPipeHostIntegrationTests
{
    [Fact(Timeout = 10_000)]
    public async Task StartAsync_ValidHandshake_StartsBidirectionalPumps()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token);
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":1}""", timeoutCts.Token);

            using var welcome = await ReadMessageAsync(client, timeoutCts.Token);
            await startTask.WaitAsync(timeoutCts.Token);

            Assert.True(host.IsConnected);
            Assert.Equal("welcome", welcome.RootElement.GetProperty("msg").GetString());
            Assert.Equal(1, welcome.RootElement.GetProperty("version").GetInt32());

            await WriteMessageAsync(
                client,
                """{"msg":"queue_pause","session_id":"session-17"}""",
                timeoutCts.Token);
            using var inbound = await host.Inbound.ReadAsync(timeoutCts.Token);
            Assert.Equal("queue_pause", inbound.RootElement.GetProperty("msg").GetString());
            Assert.Equal("session-17", inbound.RootElement.GetProperty("session_id").GetString());

            Assert.True(host.Send(new ResultFrame(42, true, null)));
            using var outbound = await ReadMessageAsync(client, timeoutCts.Token);
            Assert.Equal("result", outbound.RootElement.GetProperty("msg").GetString());
            Assert.Equal(42, outbound.RootElement.GetProperty("id").GetInt32());
            Assert.True(outbound.RootElement.GetProperty("success").GetBoolean());
            Assert.False(outbound.RootElement.TryGetProperty("error", out _));
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task Reader_LogicalLimitSmallerThanPoolBucket_DropsOversizedMessageAndResumes()
    {
        const int frameLimit = 256;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token,
            handshakeTimeout: TimeSpan.FromSeconds(2),
            maxFrameBytes: frameLimit);
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":1}""", timeoutCts.Token);
            using var welcome = await ReadMessageAsync(client, timeoutCts.Token);
            await startTask.WaitAsync(timeoutCts.Token);

            var oversized = JsonSerializer.Serialize(new
            {
                msg = "oversized",
                payload = new string('x', frameLimit),
            });
            Assert.True(Encoding.UTF8.GetByteCount(oversized) > frameLimit);
            await WriteMessageAsync(client, oversized, timeoutCts.Token);
            await WriteMessageAsync(
                client,
                """{"msg":"queue_pause","session_id":"after-oversized"}""",
                timeoutCts.Token);

            using var inbound = await host.Inbound.ReadAsync(timeoutCts.Token);
            Assert.Equal("queue_pause", inbound.RootElement.GetProperty("msg").GetString());
            Assert.Equal(
                "after-oversized",
                inbound.RootElement.GetProperty("session_id").GetString());
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task Writer_OversizedFramesNeverReachPipe_AndNextBoundedFrameStillDoes()
    {
        const int frameLimit = 256;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token,
            handshakeTimeout: TimeSpan.FromSeconds(2),
            maxFrameBytes: frameLimit);
        using var client = CreateClient(host.PipeName);
        var oversized = new OversizedTestFrame(new string('x', frameLimit));
        Assert.True(
            JsonSerializer.SerializeToUtf8Bytes(oversized, oversized.GetType(), IpcJson.Options).Length >
            frameLimit);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":1}""", timeoutCts.Token);
            using var welcome = await ReadMessageAsync(client, timeoutCts.Token);
            await startTask.WaitAsync(timeoutCts.Token);

            Assert.False(host.Send(oversized));
            Assert.Equal(
                IpcSendStatus.FrameTooLarge,
                host.SendBlockingWithStatus(oversized, CancellationToken.None));
            Assert.False(await host.SendAsync(oversized, CancellationToken.None));
            Assert.True(host.Send(new ResultFrame(73, true, null)));

            using var received = await ReadMessageAsync(client, timeoutCts.Token);
            Assert.Equal("result", received.RootElement.GetProperty("msg").GetString());
            Assert.Equal(73, received.RootElement.GetProperty("id").GetInt32());
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task StartAsync_NonHelloFirstFrame_RejectsHandshake()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token);
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"list","version":1}""", timeoutCts.Token);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => startTask.WaitAsync(timeoutCts.Token));

            Assert.Equal("Expected 'hello' as first frame, got 'list'.", error.Message);
            Assert.False(host.IsConnected);
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task StartAsync_UnsupportedVersion_RejectsHandshake()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token);
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":2}""", timeoutCts.Token);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => startTask.WaitAsync(timeoutCts.Token));

            Assert.Equal("Unsupported FZConnector IPC protocol version 2 (expected 1).", error.Message);
            Assert.False(host.IsConnected);
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task StartAsync_ConnectedClientThatNeverSendsHello_TimesOutHandshake()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token,
            handshakeTimeout: TimeSpan.FromMilliseconds(100));
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;

            var error = await Assert.ThrowsAsync<TimeoutException>(
                () => startTask.WaitAsync(timeoutCts.Token));
            Assert.Equal(
                "FZConnector connected but did not send hello before the handshake timeout.",
                error.Message);
            Assert.False(host.IsConnected);
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task StartAsync_ConnectedSilentClientThenParentCancellation_PropagatesCancellation()
    {
        using var parentCts = new CancellationTokenSource();
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            parentCts.Token,
            handshakeTimeout: TimeSpan.FromSeconds(3));
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(safetyCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;

            parentCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => startTask.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(parentCts.IsCancellationRequested);
            Assert.False(host.IsConnected);
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, parentCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task RemoteClose_ClearsConnectedState()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token);
        using var client = CreateClient(host.PipeName);
        var hostStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stoppedRegistration = host.HostToken.Register(() => hostStopped.TrySetResult());

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":1}""", timeoutCts.Token);
            using var welcome = await ReadMessageAsync(client, timeoutCts.Token);
            await startTask.WaitAsync(timeoutCts.Token);
            Assert.True(host.IsConnected);

            client.Dispose();
            await hostStopped.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(host.IsConnected);
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task DisposeAsync_ClearsConnectedState()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token);
        using var client = CreateClient(host.PipeName);

        var startTask = host.StartAsync();
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":1}""", timeoutCts.Token);
            using var welcome = await ReadMessageAsync(client, timeoutCts.Token);
            await startTask.WaitAsync(timeoutCts.Token);
            Assert.True(host.IsConnected);

            await host.DisposeAsync();

            Assert.False(host.IsConnected);
        }
        finally
        {
            await CancelAndObserveStartAsync(startTask, timeoutCts);
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task DisposeAsync_WinsBeforeConnectedPublication_StartDoesNotRepublish()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var host = new IpcPipeHost(
            $"theconnector-test-{Guid.NewGuid():N}",
            "ipc-pipe-test",
            timeoutCts.Token);
        using var client = CreateClient(host.PipeName);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.BeforeConnectedPublicationForTest = () =>
        {
            publicationEntered.TrySetResult();
            releasePublication.Task.GetAwaiter().GetResult();
        };

        var startTask = host.StartAsync();
        var startObserved = false;
        try
        {
            await client.ConnectAsync(timeoutCts.Token);
            client.ReadMode = PipeTransmissionMode.Message;
            await WriteMessageAsync(client, """{"msg":"hello","version":1}""", timeoutCts.Token);
            using var welcome = await ReadMessageAsync(client, timeoutCts.Token);
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await host.DisposeAsync();
            Assert.False(host.IsConnected);

            releasePublication.TrySetResult();
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => startTask.WaitAsync(TimeSpan.FromSeconds(2)));
            startObserved = true;
            Assert.False(host.IsConnected);
        }
        finally
        {
            releasePublication.TrySetResult();
            if (!startObserved)
            {
                try { await startTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch { }
            }
            host.BeforeConnectedPublicationForTest = null;
        }
    }

    private static NamedPipeClientStream CreateClient(string pipeName) =>
        new(
            serverName: ".",
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous);

    private static async Task WriteMessageAsync(
        NamedPipeClientStream client,
        string json,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await client.WriteAsync(bytes, cancellationToken);
        await client.FlushAsync(cancellationToken);
    }

    private static async Task<JsonDocument> ReadMessageAsync(
        NamedPipeClientStream client,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];

        do
        {
            var read = await client.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("Named pipe closed before a complete IPC message was read.");
            }

            buffer.Write(chunk, 0, read);
        }
        while (!client.IsMessageComplete);

        return JsonDocument.Parse(buffer.ToArray());
    }

    private static async Task CancelAndObserveStartAsync(
        Task startTask,
        CancellationTokenSource cancellationTokenSource)
    {
        cancellationTokenSource.Cancel();
        try
        {
            await startTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // The test body observes the semantic StartAsync outcome. This bounded
            // cleanup await only prevents an earlier assertion/setup failure from
            // leaving the pipe-start task unobserved.
        }
    }

    private sealed record OversizedTestFrame(string Payload);
}
