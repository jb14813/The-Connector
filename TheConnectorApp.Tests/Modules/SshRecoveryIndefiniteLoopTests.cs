using System;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

// Verifies the v6.5.0 indefinite SSH auto-recovery loop. Pre-v6.5.0 the loop
// had a 6-attempt ceiling — with always-failing ping that's 6 × 5s = ~30s
// before the loop exited and fell through RecoveryEnded → SshDisconnected →
// CloseSessionAsync, killing every FZ window. After Task 11 the loop runs
// forever until cancellation or success.
public class SshRecoveryIndefiniteLoopTests
{
    // The plan as written has the test sleep 20s of wall-clock time and assert
    // !IsCompleted. That's tautological: with the OLD 6-attempt × 5s ceiling
    // the loop was still on iteration 4 at t+20s, so the assertion would pass
    // on the broken code too.
    //
    // We use FakeTimeProvider instead and have RunAutoRecoveryAsync's two
    // Task.Delay sites take a TimeProvider. Advancing the fake clock past the
    // OLD 30s ceiling (we go to 40s) proves the loop is still alive without
    // burning real wall-clock time. If the indefinite-loop change failed to
    // land, the recovery task would have completed by t=30s fake, so the
    // !IsCompleted assertion would fire.
    [Fact(Timeout = 30_000)]
    public async Task RunAutoRecoveryAsync_AlwaysFailingPing_LoopAliveAfterOldCeiling_ExitsOnCancel()
    {
        // FakeTimeProvider is the Microsoft.Extensions.TimeProvider.Testing
        // implementation; advancing it satisfies any pending Task.Delay that
        // was scheduled against the same provider.
        var clock = new ObservableFakeTimeProvider();

        // Real SshConnectionManager — its ctor is parameterless and we never
        // call ConnectAsync on it, so IsConnected stays false for the duration
        // of the test. The loop only reads _sshManager.IsConnected.
        using var sshMgr = new SshConnectionManager();

        // syncContext: null — PostToUi degrades to a direct-invoke, so the
        // finally's RecoveryEnded fires inline on the test thread without
        // needing a WinForms message pump.
        using var module = new SshModule(sshMgr, syncContext: null, lifetimeToken: CancellationToken.None);

        // Inject the seams. _pingFunc returns false synchronously (always-failing
        // ping) AND counts invocations so we can prove the loop ran more
        // iterations than the OLD 6-attempt ceiling. _clock routes the loop's
        // Task.Delay calls through FakeTimeProvider.
        int pingCalls = 0;
        module._clock = clock;
        module._pingFunc = _ =>
        {
            Interlocked.Increment(ref pingCalls);
            return Task.FromResult(false);
        };

        using var cts = new CancellationTokenSource();
        var recoveryTask = module.RunAutoRecoveryAsyncForTest("192.0.2.1", cts.Token);

        try
        {
            // Registration 1 is the heartbeat timer; registration 2 is the
            // loop's first 5s delay. Before every advance, wait for and assert
            // the exact next delay registration. This proves fake time cannot
            // jump ahead before the recovery continuation is ready.
            int delayRegistration = 2;
            await clock.WaitForTimerRegistrationAsync(
                delayRegistration,
                TimeSpan.FromSeconds(1));

            for (int i = 0; i < 8; i++)
            {
                Assert.Equal(
                    TimeSpan.FromSeconds(5),
                    clock.GetTimerDueTime(delayRegistration));
                clock.Advance(TimeSpan.FromSeconds(5));
                delayRegistration++;
                await clock.WaitForTimerRegistrationAsync(
                    delayRegistration,
                    TimeSpan.FromSeconds(1));
            }

            // 8 × 5s = 40s of fake time — well past the OLD 30s ceiling. With the
            // pre-v6.5.0 loop the recovery task would already have completed; with
            // the indefinite loop it must still be running.
            Assert.False(
                recoveryTask.IsCompleted,
                "Loop should still be running after 40s fake-clock advance — the v6.5.0 indefinite loop must outlive the old 30s ceiling.");

            // One initial ping plus one after each completed delay. Waiting for
            // registration 10 proves all nine loop iterations reached their next
            // wait; the old six-attempt implementation cannot satisfy this.
            Assert.Equal(9, Volatile.Read(ref pingCalls));
        }
        finally
        {
            // Always release the pending fake delay so a failed assertion cannot
            // leave the recovery task running beyond the test.
            cts.Cancel();
            await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // The two Task.Delay sites catch OCE locally, so cancellation completes
        // the outer task successfully rather than faulting or cancelling it.
        Assert.True(
            recoveryTask.IsCompletedSuccessfully,
            "Loop should exit cleanly (RanToCompletion) on cancellation, not fault or surface a TaskCanceledException.");
    }
}
