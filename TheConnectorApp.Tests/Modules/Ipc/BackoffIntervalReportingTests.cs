using System;
using System.Linq;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Verifies that the "Reconnect failed — retrying in Xs" LogFrame text sent by
// ReconnectWithBackoffAsync reports the correct NEXT delay after each failed
// attempt. After attempts 1, 2, 3, 4, 5, 6 the reported delays must be:
//   5s → 15s → 30s → 60s → 60s → 60s
// This test exercises the SendLog call path inside the catch block of
// ReconnectWithBackoffAsync and confirms the nextWait computation is correct
// at and beyond the steady-state boundary.
public class BackoffIntervalReportingTests
{
    [Fact(Timeout = 10_000)]
    public async Task NextDelay_ComputedCorrectlyAcrossSteadyBoundary()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        // Connect always fails so we can observe all six "retrying in Xs" messages.
        harness.SetConnectBehavior(ConnectBehaviorValue.AlwaysFails);
        harness.TriggerFault(new Exception("test transport fault"));

        // Wait for and verify each production timer before advancing it. A
        // registration proves the preceding attempt failed and actually
        // parked on the reported next delay; no scheduler grace is required.
        // After attempt 0 fails → wait 5s  → attempt 1
        // After attempt 1 fails → wait 15s → attempt 2
        // After attempt 2 fails → wait 30s → attempt 3
        // After attempt 3 fails → wait 60s → attempt 4
        // After attempt 4 fails → wait 60s → attempt 5
        // After attempt 5 fails → wait 60s → attempt 6 (cancel while parked)
        await harness.WaitForBackoffTimerAsync(1, TimeSpan.FromSeconds(5));
        harness.AdvanceClock(TimeSpan.FromSeconds(5));
        await harness.WaitForBackoffTimerAsync(2, TimeSpan.FromSeconds(15));
        harness.AdvanceClock(TimeSpan.FromSeconds(15));
        await harness.WaitForBackoffTimerAsync(3, TimeSpan.FromSeconds(30));
        harness.AdvanceClock(TimeSpan.FromSeconds(30));
        await harness.WaitForBackoffTimerAsync(4, TimeSpan.FromSeconds(60));
        harness.AdvanceClock(TimeSpan.FromSeconds(60));
        await harness.WaitForBackoffTimerAsync(5, TimeSpan.FromSeconds(60));
        harness.AdvanceClock(TimeSpan.FromSeconds(60));
        await harness.WaitForBackoffTimerAsync(6, TimeSpan.FromSeconds(60));

        // Cancel while attempt 6's delay is pending; cancellation itself must
        // release the wait, so no final fake-time advance is necessary.
        harness.CancelSupervisor();
        await harness.WaitForSupervisorExitAsync(TimeSpan.FromSeconds(5));

        // Extract all "retrying in" LogFrames sent by SendLog via the FakePipeHost.
        // The sixth timer registration proves all six retry logs were emitted
        // before cancellation.
        var retryLogs = harness.SentFrames
            .OfType<LogFrame>()
            .Where(f => f.Text.Contains("retrying in"))
            .Select(f => f.Text)
            .ToList();

        Assert.Equal(6, retryLogs.Count);

        // Verify the exact retry delay text in order.
        Assert.Contains("retrying in 5s",  retryLogs[0]);
        Assert.Contains("retrying in 15s", retryLogs[1]);
        Assert.Contains("retrying in 30s", retryLogs[2]);
        Assert.Contains("retrying in 60s", retryLogs[3]);
        Assert.Contains("retrying in 60s", retryLogs[4]);

        Assert.Contains("retrying in 60s", retryLogs[5]);
    }
}
