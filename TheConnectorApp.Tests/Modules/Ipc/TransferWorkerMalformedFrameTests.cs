using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class TransferWorkerMalformedFrameTests
{
    [Fact(Timeout = 10_000)]
    public async Task MalformedOutOfBandFrame_DoesNotBlockFollowingControlFrame()
    {
        await using var host = new FakePipeHost();
        await host.StartAsync();
        await using var worker = CreateWorker(host, new NullTransferClient());
        worker.Start();

        try
        {
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"cancel","id":"wrong-type","session_id":"session-1"}"""));
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"delete","id":31,"session_id":"session-1","path":"/logs","files":["after.txt"]}"""));

            var result = await host.WaitForSentFrameAsync<ResultFrame>(
                frame => frame.Id == 31,
                TimeSpan.FromSeconds(3),
                "control result after malformed out-of-band frame");

            Assert.True(result.Success);
            Assert.Equal(2, worker._dispatchedFrameCount);
        }
        finally
        {
            host.CompleteInbound();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task MalformedControlFrame_DoesNotBlockFollowingControlFrame()
    {
        await using var host = new FakePipeHost();
        await host.StartAsync();
        await using var worker = CreateWorker(host, new NullTransferClient());
        worker.Start();

        try
        {
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"list","id":"wrong-type","session_id":"session-1","path":"/"}"""));
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"delete","id":32,"session_id":"session-1","path":"/logs","files":["after.txt"]}"""));

            var result = await host.WaitForSentFrameAsync<ResultFrame>(
                frame => frame.Id == 32,
                TimeSpan.FromSeconds(3),
                "control result after malformed control frame");

            Assert.True(result.Success);
            Assert.Equal(2, worker._dispatchedFrameCount);
        }
        finally
        {
            host.CompleteInbound();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task MalformedTransferFrame_DoesNotBlockFollowingTransferFrame()
    {
        await using var host = new FakePipeHost();
        await host.StartAsync();
        await using var worker = CreateWorker(
            host,
            new SftpTransferClient("127.0.0.1", 22, "test-user", "test-password"));
        worker.Start();
        var missingLocalPath = Path.Combine(
            Path.GetTempPath(),
            $"tc-malformed-{Guid.NewGuid():N}.bin");
        Assert.False(File.Exists(missingLocalPath));

        try
        {
            host.FeedInbound(JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                msg = "upload",
                id = "wrong-type",
                session_id = "session-1",
                remote_path = "/remote/bad.bin",
                local_path = missingLocalPath,
            })));
            host.FeedInbound(JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                msg = "upload",
                id = 33,
                session_id = "session-1",
                remote_path = "/remote/after.bin",
                local_path = missingLocalPath,
            })));

            var result = await host.WaitForSentFrameAsync<TransferDoneFrame>(
                frame => frame.Id == 33,
                TimeSpan.FromSeconds(3),
                "transfer result after malformed transfer frame");

            Assert.False(result.Success);
            Assert.Equal("Local file not found", result.Error);
            Assert.Equal(2, worker._dispatchedFrameCount);
        }
        finally
        {
            host.CompleteInbound();
        }
    }

    private static TransferWorker CreateWorker(FakePipeHost host, ITransferClient client) =>
        new(
            host,
            client,
            sessionId: "session-1",
            logTag: "malformed-frame-test",
            parentToken: CancellationToken.None);
}
