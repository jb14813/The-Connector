using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Xunit;
using TheConnectorApp.Services;

namespace TheConnectorApp.Tests.Services;

public class DailyUpdateSchedulerTests
{
    // Builds options with safe defaults; tests override only what they assert.
    // SubscribeSystemEvents=false keeps tests off the real OS event sources.
    private static DailyUpdateSchedulerOptions Options(
        Func<string?, CancellationToken, Task<UpdateCheckResult>> runCheck,
        Func<DateOnly?>? read = null,
        Action<DateOnly>? write = null,
        Func<bool>? startupEnabled = null,
        Func<bool>? dailyEnabled = null,
        Func<string?>? installerPath = null,
        CancellationToken lifetimeToken = default) => new()
    {
        RunCheck = runCheck,
        ReadLastCheckDate = read ?? (() => null),
        WriteLastCheckDate = write ?? (_ => { }),
        StartupCheckEnabled = startupEnabled ?? (() => true),
        DailyCheckEnabled = dailyEnabled ?? (() => true),
        Today = () => new DateOnly(2026, 6, 9),
        GetInstallerPath = installerPath ?? (() => @"\\share\Installer.exe"),
        LifetimeToken = lifetimeToken,
        SubscribeSystemEvents = false,
    };

    private static Task<UpdateCheckResult> Outcome(UpdateCheckOutcome o)
        => Task.FromResult(new UpdateCheckResult(o));

    [Fact]
    public void IsUserReturnSessionSwitchReason_MatchesSupportedSignals()
    {
        HashSet<SessionSwitchReason> supported =
        [
            SessionSwitchReason.SessionUnlock,
            SessionSwitchReason.SessionLogon,
            SessionSwitchReason.ConsoleConnect,
            SessionSwitchReason.RemoteConnect
        ];

        foreach (var reason in Enum.GetValues<SessionSwitchReason>())
        {
            Assert.Equal(
                supported.Contains(reason),
                DailyUpdateScheduler.IsUserReturnSessionSwitchReason(reason));
        }
    }

    [Fact]
    public void Constructor_MissingRunCheck_Throws()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            new DailyUpdateScheduler(new DailyUpdateSchedulerOptions
            {
                RunCheck = null,
                SubscribeSystemEvents = false,
            }));

        Assert.Equal("options", error.ParamName);
        Assert.Contains("RunCheck is required", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunStartupCheck_ToggleOff_DoesNotCheck()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); },
            startupEnabled: () => false));
        await s.RunStartupCheck();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RunStartupCheck_Definitive_RecordsDate_AndBurns()
    {
        int calls = 0; DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); },
            write: d => written = d));
        await s.RunStartupCheck();
        await s.RunStartupCheck(); // burned — mirrors the old reservation semantics
        Assert.Equal(1, calls);
        Assert.Equal(new DateOnly(2026, 6, 9), written);
    }

    [Fact]
    public async Task RunStartupCheck_RemoteUnreachable_NoRecord_NoBurn()
    {
        int calls = 0; DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.RemoteUnreachable); },
            write: d => written = d));
        await s.RunStartupCheck();
        await s.RunStartupCheck(); // released — transient outcomes allow retry
        Assert.Equal(2, calls);
        Assert.Null(written);
    }

    [Fact]
    public async Task RunStartupCheck_CapturesInstallerPathOnce_AndForwardsLifetimeToken()
    {
        using var lifetime = new CancellationTokenSource();
        int pathReads = 0;
        string? capturedPath = null;
        CancellationToken capturedToken = default;
        using var s = new DailyUpdateScheduler(Options(
            (path, token) =>
            {
                capturedPath = path;
                capturedToken = token;
                return Outcome(UpdateCheckOutcome.UpToDate);
            },
            installerPath: () =>
            {
                pathReads++;
                return pathReads == 1 ? @"\\share\captured-installer.exe" : null;
            },
            lifetimeToken: lifetime.Token));

        await s.RunStartupCheck();

        Assert.Equal(1, pathReads);
        Assert.Equal(@"\\share\captured-installer.exe", capturedPath);
        Assert.Equal(lifetime.Token, capturedToken);
    }

    [Fact]
    public async Task RunStartupCheck_DateWriteThrows_StillBurnsDefinitiveOutcome()
    {
        int calls = 0;
        int writes = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) =>
            {
                calls++;
                return Outcome(UpdateCheckOutcome.UpToDate);
            },
            write: _ =>
            {
                writes++;
                throw new IOException("settings unavailable");
            }));

        await s.RunStartupCheck();
        await s.RunStartupCheck();

        Assert.Equal(1, calls);
        Assert.Equal(1, writes);
    }

    // Spec §4.5: a path-correction retry (routed through RunStartupCheck) must
    // still work the same day after NotConfigured — record the date (no daily
    // hammering) but do NOT burn the startup/retry entry point.
    [Fact]
    public async Task RunStartupCheck_NotConfigured_RecordsDate_ButDoesNotBurn()
    {
        int calls = 0; DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.NotConfigured); },
            write: d => written = d));
        await s.RunStartupCheck();
        await s.RunStartupCheck();
        Assert.Equal(2, calls);
        Assert.Equal(new DateOnly(2026, 6, 9), written);
    }

    [Fact]
    public async Task RunGatedCheck_Due_RunsAndRecords()
    {
        int calls = 0; DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); },
            read: () => new DateOnly(2026, 6, 8), // yesterday → due
            write: d => written = d));
        await s.RunGatedCheck();
        Assert.Equal(1, calls);
        Assert.Equal(new DateOnly(2026, 6, 9), written);
    }

    [Fact]
    public async Task RunGatedCheck_SameDay_NoOp()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); },
            read: () => new DateOnly(2026, 6, 9))); // already checked today
        await s.RunGatedCheck();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RunGatedCheck_FutureRecordedDate_NoOp()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) =>
            {
                calls++;
                return Outcome(UpdateCheckOutcome.UpToDate);
            },
            read: () => new DateOnly(2026, 6, 10)));

        await s.RunGatedCheck();

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RunGatedCheck_DateReadThrows_TreatsCheckAsDue()
    {
        int calls = 0;
        DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) =>
            {
                calls++;
                return Outcome(UpdateCheckOutcome.UpToDate);
            },
            read: () => throw new IOException("settings unavailable"),
            write: date => written = date));

        await s.RunGatedCheck();

        Assert.Equal(1, calls);
        Assert.Equal(new DateOnly(2026, 6, 9), written);
    }

    [Fact]
    public async Task RunGatedCheck_ToggleOff_NoOp()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); },
            dailyEnabled: () => false));
        await s.RunGatedCheck();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RunGatedCheck_RemoteUnreachable_NotRecorded_NextSignalRetries()
    {
        int calls = 0; DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.RemoteUnreachable); },
            write: d => written = d));
        await s.RunGatedCheck();
        await s.RunGatedCheck(); // date never recorded → still due → retries
        Assert.Equal(2, calls);
        Assert.Null(written);
    }

    // Review M2: the in-flight claim (not the date) is what makes a concurrent
    // second caller a no-op — the date isn't recorded until the check completes.
    [Fact(Timeout = 10_000)]
    public async Task SingleFlight_StartupAndGated_OnlyOneCheckRuns()
    {
        int calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var s = new DailyUpdateScheduler(Options(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                return release.Task;
            }));
        var startup = s.RunStartupCheck();
        Task gated = Task.CompletedTask;
        bool startupObserved = false;
        bool gatedObserved = true;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            gated = s.RunGatedCheck();
            gatedObserved = false;
            await gated.WaitAsync(TimeSpan.FromSeconds(3)); // sees in-flight → bails synchronously
            gatedObserved = true;
            Assert.Equal(1, Volatile.Read(ref calls));
            release.SetResult(new UpdateCheckResult(UpdateCheckOutcome.UpToDate));
            await startup.WaitAsync(TimeSpan.FromSeconds(3));
            startupObserved = true;
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult(new UpdateCheckResult(UpdateCheckOutcome.UpToDate));
            if (!gatedObserved)
            {
                try { await gated.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* preserve the primary assertion or timeout */ }
            }
            if (!startupObserved)
            {
                try { await startup.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* preserve the primary assertion or task failure */ }
            }
        }
    }

    [Fact]
    public async Task RunCheck_Throws_ReleasesInFlight()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; throw new InvalidOperationException("boom"); }));
        await s.RunStartupCheck(); // exception swallowed + logged internally
        await s.RunStartupCheck(); // in-flight released → runs again
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RunCheck_Canceled_ReleasesInFlightWithoutRecordingDate()
    {
        int calls = 0;
        DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) =>
            {
                calls++;
                return Task.FromCanceled<UpdateCheckResult>(new CancellationToken(canceled: true));
            },
            write: date => written = date));

        await s.RunStartupCheck();
        await s.RunStartupCheck();

        Assert.Equal(2, calls);
        Assert.Null(written);
    }

    [Fact]
    public async Task Dispose_BlocksFurtherChecks()
    {
        int calls = 0;
        var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); }));
        s.Dispose();
        await s.RunStartupCheck();
        await s.RunGatedCheck();
        await s.RunRetryCheck();
        Assert.Equal(0, calls);
    }

    [Theory(Timeout = 10_000)]
    [InlineData("startup")]
    [InlineData("gated")]
    [InlineData("retry")]
    public async Task Dispose_RacingEntryBeforeClaim_DoesNotStartCheck(string entryPoint)
    {
        using var pathEntered = new ManualResetEventSlim(false);
        using var releasePath = new ManualResetEventSlim(false);
        int calls = 0;
        var scheduler = new DailyUpdateScheduler(Options(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Outcome(UpdateCheckOutcome.UpToDate);
            },
            installerPath: () =>
            {
                pathEntered.Set();
                releasePath.Wait();
                return @"\\share\Installer.exe";
            }));

        var run = Task.Run(() => entryPoint switch
        {
            "startup" => scheduler.RunStartupCheck(),
            "gated" => scheduler.RunGatedCheck(),
            "retry" => scheduler.RunRetryCheck(),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected entry point: {entryPoint}"),
        });

        try
        {
            Assert.True(pathEntered.Wait(TimeSpan.FromSeconds(3)),
                "The scheduler did not reach the installer-path lookup.");
            scheduler.Dispose();
            releasePath.Set();
            await run.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(0, Volatile.Read(ref calls));
        }
        finally
        {
            scheduler.Dispose();
            releasePath.Set();
            try { await run.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { /* preserve the primary assertion or timeout */ }
        }
    }

    // ── RunRetryCheck (review P1) ───────────────────────────────────────
    // The Settings path-correction retry bypasses the startup TOGGLE and the
    // date gate (spec §4.5 "unchanged behavior") while keeping the
    // single-flight claim and the definitive burn.

    [Fact]
    public async Task RunRetryCheck_StartupToggleOff_StillChecks()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); },
            startupEnabled: () => false));
        await s.RunRetryCheck();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RunRetryCheck_AfterBurnedStartup_NoOps()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.UpToDate); }));
        await s.RunStartupCheck(); // definitive → burns
        await s.RunRetryCheck();   // same-process retry no-ops (old reservation semantics)
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RunRetryCheck_AfterNotConfigured_RunsAgain()
    {
        int calls = 0;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.NotConfigured); }));
        await s.RunRetryCheck(); // not burned → a later path correction re-checks
        await s.RunRetryCheck();
        Assert.Equal(2, calls);
    }

    // The old EnsureRemoteUpdateCheck short-circuited a null path BEFORE
    // claiming (removed 2026-06-09; see git history). Preserved: an unconfigured machine gets
    // zero checks, zero date stamps, zero settings writes (review: NotConfigured
    // write-churn regression).
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UnconfiguredInstallerPath_NoCheck_NoStamp_AnyEntryPoint(string? installerPath)
    {
        int calls = 0; DateOnly? written = null;
        using var s = new DailyUpdateScheduler(Options(
            (_, _) => { calls++; return Outcome(UpdateCheckOutcome.NotConfigured); },
            write: d => written = d,
            installerPath: () => installerPath));
        await s.RunStartupCheck();
        await s.RunGatedCheck();
        await s.RunRetryCheck();
        Assert.Equal(0, calls);
        Assert.Null(written);
    }
}
