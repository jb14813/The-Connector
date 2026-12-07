using Xunit;

namespace FZConnector.IpcIntegrationTests;

public sealed class OversizedFrameTests
{
    [Fact(Timeout = 45_000)]
    public async Task OversizedValidFrame_DoesNotDisconnectBeforeNextSessionRequest()
    {
        await using var fixture = await FzConnectorProcessFixture.StartAsync();

        string padding = new('x', 1_100_000);
        await fixture.WriteFrameAsync(
            new { msg = "welcome", padding },
            TimeSpan.FromSeconds(10));

        await ProtocolTestDriver.OpenSessionAndAssertAckAsync(
            fixture,
            "oversized-frame-regression");
    }
}
