using System.Diagnostics;
using System.Text;
using Xunit;

namespace FZConnector.IpcIntegrationTests;

public sealed class CrossProcessContractTests
{
    [Fact(Timeout = 45_000)]
    public async Task HelloAndOpenSession_AcknowledgesExactSession()
    {
        await using var fixture = await FzConnectorProcessFixture.StartAsync();

        await ProtocolTestDriver.OpenSessionAndAssertAckAsync(fixture, "handshake-session");
    }

    [Fact(Timeout = 45_000)]
    public async Task MalformedAndWrongTypedFrames_DoNotKillReader()
    {
        await using var fixture = await FzConnectorProcessFixture.StartAsync();

        await fixture.WriteRawFrameAsync(
            Encoding.UTF8.GetBytes("{not-json"),
            TimeSpan.FromSeconds(10));
        await fixture.WriteRawFrameAsync(
            Encoding.UTF8.GetBytes("{\"msg\":42}"),
            TimeSpan.FromSeconds(10));

        await ProtocolTestDriver.OpenSessionAndAssertAckAsync(fixture, "post-invalid-session");
    }

    [Fact(Timeout = 60_000)]
    public async Task TwoInstances_KeepPipesAndSessionsIsolated()
    {
        FzConnectorProcessFixture? first = null;
        FzConnectorProcessFixture? second = null;
        try
        {
            first = await FzConnectorProcessFixture.StartAsync();
            second = await FzConnectorProcessFixture.StartAsync();

            Assert.NotEqual(first.ProcessId, second.ProcessId);
            Assert.NotEqual(first.OwnedRoot, second.OwnedRoot);

            await Task.WhenAll(
                ProtocolTestDriver.OpenSessionAndAssertAckAsync(first, "isolated-first"),
                ProtocolTestDriver.OpenSessionAndAssertAckAsync(second, "isolated-second"));
        }
        finally
        {
            try
            {
                if (second is not null)
                {
                    await second.DisposeAsync();
                }
            }
            finally
            {
                if (first is not null)
                {
                    await first.DisposeAsync();
                }
            }
        }
    }

    [Fact(Timeout = 45_000)]
    public async Task Dispose_StopsExactProcessAndDeletesOwnedProfile()
    {
        await using FzConnectorProcessFixture fixture = await FzConnectorProcessFixture.StartAsync();
        string ownedRoot = fixture.OwnedRoot;
        using Process observer = Process.GetProcessById(fixture.ProcessId);

        await fixture.DisposeAsync();
        await fixture.DisposeAsync();

        Assert.True(observer.HasExited);
        Assert.False(Directory.Exists(ownedRoot));
    }

    [Fact(Timeout = 60_000)]
    public async Task GracefulClose_WhileUiCallbacksArrive_ExitsCleanly()
    {
        await using FzConnectorProcessFixture fixture = await FzConnectorProcessFixture.StartAsync();
        await ProtocolTestDriver.OpenSessionAndAssertAckAsync(
            fixture,
            "shutdown-callback-session",
            settleInitialList: true);

        var initialBurstSent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalBurst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finalBurstAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int sent = 0;
        Task writer = Task.Run(async () =>
        {
            for (int i = 0; i < 256; i++)
            {
                if (i == 32)
                {
                    await fixture.WriteFrameAsync(
                        new
                        {
                            msg = "open_session",
                            session_id = "shutdown-callback-session",
                            device_name = "IPC-SHUTDOWN-SENTINEL",
                            local_dir = string.Empty,
                            remote_dir = "/",
                        },
                        TimeSpan.FromSeconds(2));
                    Interlocked.Increment(ref sent);
                    initialBurstSent.TrySetResult();
                    await releaseFinalBurst.Task;
                    continue;
                }

                try
                {
                    if (i == 33)
                    {
                        finalBurstAttempted.TrySetResult();
                    }

                    await fixture.WriteFrameAsync(
                        new { msg = "remote_state_changed", path = string.Empty },
                        TimeSpan.FromSeconds(2));
                    Interlocked.Increment(ref sent);
                }
                catch (Exception ex) when (
                    ex is IOException or ObjectDisposedException or TimeoutException)
                {
                    return;
                }
            }
        });

        try
        {
            await initialBurstSent.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ProtocolTestDriver.AssertSessionAcksAsync(
                fixture,
                "shutdown-callback-session",
                expectedCount: 1);

            Task gracefulClose = fixture.RequestGracefulExitAsync(TimeSpan.FromSeconds(10));
            releaseFinalBurst.TrySetResult();

            await finalBurstAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await gracefulClose;
            await writer.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(sent >= 33);
            Assert.Equal(0, fixture.ExitCode);
        }
        finally
        {
            releaseFinalBurst.TrySetResult();
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
