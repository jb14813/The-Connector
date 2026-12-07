using System;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class IpcPipeHostSendTests
{
    [Fact]
    public async Task BlockingSends_HealthyQueue_ReturnTrue()
    {
        await using var host = NewHost();

        Assert.True(host.SendBlocking(
            new ResultFrame(1, true, null),
            CancellationToken.None));
        Assert.True(await host.SendAsync(
            new ResultFrame(2, true, null),
            CancellationToken.None));
    }

    [Fact]
    public async Task SendVariants_SerializationFailure_ReturnFalseWithoutConsumingCapacity()
    {
        await using var controlHost = NewHost();
        var controlCapacity = FillOutboundQueue(controlHost);
        await controlHost.DisposeAsync();

        await using var host = NewHost();
        var cyclic = new CyclicFrame();
        cyclic.Value = cyclic;

        Assert.False(host.Send(cyclic));
        Assert.False(host.SendBlocking(cyclic, CancellationToken.None));
        Assert.False(await host.SendAsync(cyclic, CancellationToken.None));
        Assert.Equal(controlCapacity, FillOutboundQueue(host));
    }

    [Fact(Timeout = 10_000)]
    public async Task SendAsync_FullQueue_WaitsUntilDisposeThenReturnsFalse()
    {
        await using var host = NewHost();
        var hostToken = host.HostToken;

        var accepted = FillOutboundQueue(host);

        var pending = host.SendAsync(
            new ResultFrame(accepted + 2, true, null),
            CancellationToken.None).AsTask();

        Assert.False(pending.IsCompleted);

        await host.DisposeAsync();

        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(hostToken.IsCancellationRequested);
        Assert.False(await host.SendAsync(
            new ResultFrame(accepted + 3, true, null),
            CancellationToken.None));
    }

    [Fact(Timeout = 10_000)]
    public async Task BlockingSends_PreCancelled_ReturnFalseWithoutConsumingCapacity()
    {
        await using var controlHost = NewHost();
        var controlCapacity = FillOutboundQueue(controlHost);
        await controlHost.DisposeAsync();

        await using var host = NewHost();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.False(host.SendBlocking(
            new ResultFrame(1, true, null),
            cts.Token));
        Assert.False(await host.SendAsync(
            new ResultFrame(2, true, null),
            cts.Token));

        Assert.Equal(controlCapacity, FillOutboundQueue(host));
    }

    [Fact(Timeout = 10_000)]
    public async Task SendBlocking_FullQueue_DisposeUnblocksWithFalse()
    {
        await using var host = NewHost();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FillOutboundQueue(host);

        bool? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            entered.TrySetResult();
            try
            {
                result = host.SendBlocking(
                    new ResultFrame(5000, true, null),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                completed.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "IpcPipeHost SendBlocking test"
        };

        thread.Start();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(
                SpinWait.SpinUntil(
                    () => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(2)),
                "SendBlocking thread did not enter a blocking wait.");
            Assert.False(completed.Task.IsCompleted);

            await host.DisposeAsync();

            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(thread.Join(TimeSpan.FromSeconds(2)), "SendBlocking thread did not exit.");
            Assert.Null(error);
            Assert.False(result);
        }
        finally
        {
            await host.DisposeAsync();
            thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(SendVariant.NonBlocking)]
    [InlineData(SendVariant.Blocking)]
    [InlineData(SendVariant.Async)]
    public async Task SendVariants_ExactLimitAccepted_LimitPlusOneRejectedWithoutConsumingCapacity(
        SendVariant variant)
    {
        const int frameLimit = 256;
        var exact = CreateFrameWithSerializedLength(frameLimit);
        var oversized = CreateFrameWithSerializedLength(frameLimit + 1);
        Assert.Equal(frameLimit, SerializedLength(exact));
        Assert.Equal(frameLimit + 1, SerializedLength(oversized));

        await using var controlHost = NewHost(frameLimit);
        Assert.True(await SendVariantAsync(controlHost, variant, exact));
        var controlRemainingCapacity = FillOutboundQueue(controlHost);
        await controlHost.DisposeAsync();

        await using var host = NewHost(frameLimit);
        Assert.True(await SendVariantAsync(host, variant, exact));
        Assert.False(await SendVariantAsync(host, variant, oversized));
        Assert.Equal(controlRemainingCapacity, FillOutboundQueue(host));
    }

    [Fact]
    public async Task SendBlockingStatus_OversizedFrame_ReturnsFrameTooLargeBeforeQueueAdmission()
    {
        const int frameLimit = 256;
        await using var host = NewHost(frameLimit);
        var oversized = CreateFrameWithSerializedLength(frameLimit + 1);

        var status = host.SendBlockingWithStatus(oversized, CancellationToken.None);

        Assert.Equal(IpcSendStatus.FrameTooLarge, status);
        Assert.Equal(256, FillOutboundQueue(host));
    }

    private static IpcPipeHost NewHost() =>
        new(
            $"theconnector-send-test-{Guid.NewGuid():N}",
            "ipc-send-test",
            CancellationToken.None);

    private static IpcPipeHost NewHost(int maxFrameBytes) =>
        new(
            $"theconnector-send-test-{Guid.NewGuid():N}",
            "ipc-send-test",
            CancellationToken.None,
            TimeSpan.FromSeconds(1),
            maxFrameBytes);

    private static async Task<bool> SendVariantAsync(
        IpcPipeHost host,
        SendVariant variant,
        SizedFrame frame) => variant switch
        {
            SendVariant.NonBlocking => host.Send(frame),
            SendVariant.Blocking => host.SendBlocking(frame, CancellationToken.None),
            SendVariant.Async => await host.SendAsync(frame, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

    private static SizedFrame CreateFrameWithSerializedLength(int targetLength)
    {
        var overhead = SerializedLength(new SizedFrame(string.Empty));
        Assert.True(targetLength >= overhead);
        return new SizedFrame(new string('x', targetLength - overhead));
    }

    private static int SerializedLength(SizedFrame frame) =>
        JsonSerializer.SerializeToUtf8Bytes(frame, frame.GetType(), IpcJson.Options).Length;

    private static int FillOutboundQueue(IpcPipeHost host)
    {
        const int SafetyLimit = 4096;
        for (var id = 1; id <= SafetyLimit; id++)
        {
            if (!host.Send(new ResultFrame(id, true, null)))
            {
                Assert.True(id > 1, "The outbound queue rejected its first frame.");
                return id - 1;
            }
        }

        Assert.Fail($"The outbound queue accepted more than {SafetyLimit} frames without applying backpressure.");
        return 0;
    }

    private sealed class CyclicFrame
    {
        public object? Value { get; set; }
    }

    private sealed record SizedFrame(
        [property: JsonPropertyName("payload")] string Payload);

    public enum SendVariant
    {
        NonBlocking,
        Blocking,
        Async,
    }
}
