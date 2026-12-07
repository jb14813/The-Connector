using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace FZConnector.IpcIntegrationTests;

internal static class ProtocolTestDriver
{
    internal static async Task AssertSessionAcksAsync(
        FzConnectorProcessFixture fixture,
        string sessionId,
        int expectedCount)
    {
        int received = 0;
        var stopwatch = Stopwatch.StartNew();
        while (received < expectedCount)
        {
            TimeSpan remaining = TimeSpan.FromSeconds(15) - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            using JsonDocument response = await fixture.ReadFrameAsync(remaining);
            JsonElement root = response.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("msg", out JsonElement message) &&
                message.ValueKind == JsonValueKind.String &&
                message.GetString() == "session_ack")
            {
                Assert.Equal(sessionId, root.GetProperty("session_id").GetString());
                received++;
            }
        }

        Assert.Equal(expectedCount, received);
    }

    internal static async Task OpenSessionAndAssertAckAsync(
        FzConnectorProcessFixture fixture,
        string sessionId,
        bool settleInitialList = false)
    {
        await fixture.WriteFrameAsync(
            new
            {
                msg = "open_session",
                session_id = sessionId,
                device_name = "IPC-TEST",
                local_dir = string.Empty,
                remote_dir = "/",
            },
            TimeSpan.FromSeconds(10));

        var stopwatch = Stopwatch.StartNew();
        bool acknowledged = false;
        bool listSettled = !settleInitialList;
        for (int i = 0; i < 32; i++)
        {
            TimeSpan remaining = TimeSpan.FromSeconds(15) - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            using JsonDocument response = await fixture.ReadFrameAsync(remaining);
            JsonElement root = response.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("msg", out JsonElement message) ||
                message.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            switch (message.GetString())
            {
                case "session_ack":
                    Assert.Equal(sessionId, root.GetProperty("session_id").GetString());
                    acknowledged = true;
                    break;

                case "list":
                    int requestId = root.GetProperty("id").GetInt32();
                    string path = root.GetProperty("path").GetString() ?? "/";
                    await fixture.WriteFrameAsync(
                        new
                        {
                            msg = "list_result",
                            id = requestId,
                            session_id = sessionId,
                            success = true,
                            path,
                            entries = Array.Empty<object>(),
                        },
                        TimeSpan.FromSeconds(10));
                    listSettled = true;
                    break;
            }

            if (acknowledged && listSettled)
            {
                return;
            }
        }

        Assert.Fail(
            $"FZConnector did not complete the expected session boundary. " +
            $"Acknowledged={acknowledged}; InitialListSettled={listSettled}.");
    }
}
