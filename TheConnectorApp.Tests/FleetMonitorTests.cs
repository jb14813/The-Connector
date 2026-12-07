using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class FleetMonitorTests
{
    [Fact]
    public async Task Open_ResetsRowsAndProbesEachValidIpv4OnlyOnce()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory(
        [
            Entry("N100AA", "SN-100", "10.0.0.1"),
            Entry("N100AB", "SN-101", " 10.0.0.1 "),
            Entry("N100AC", "SN-102", "not-an-ip"),
            Entry("N100AD", "SN-103", "2001:db8::1")
        ]);

        monitor.Open();

        Assert.Equal(
            [FleetReachabilityStatus.Unknown, FleetReachabilityStatus.Unknown,
             FleetReachabilityStatus.InvalidIp, FleetReachabilityStatus.InvalidIp],
            monitor.CurrentSnapshot.Rows.Select(row => row.Status));

        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(1);

        Assert.Single(probe.Calls);
        Assert.Equal(IPAddress.Parse("10.0.0.1"), probe.Calls[0].Address);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), probe.Calls[0].Timeout);
        Assert.Equal(
            [FleetReachabilityStatus.Checking, FleetReachabilityStatus.Checking,
             FleetReachabilityStatus.InvalidIp, FleetReachabilityStatus.InvalidIp],
            monitor.CurrentSnapshot.Rows.Select(row => row.Status));

        probe.Calls[0].Complete(success: true, latencyMs: 37);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Online);

        Assert.All(monitor.CurrentSnapshot.Rows.Take(2), row =>
        {
            Assert.Equal(FleetReachabilityStatus.Online, row.Status);
            Assert.Equal(37, row.LatencyMs);
        });
    }

    [Fact]
    public async Task Scheduler_NeverStartsMoreThanSixteenConcurrentProbes()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory(Enumerable.Range(1, 20)
            .Select(index => Entry($"N{index:000}AA", $"SN-{index:000}", $"10.0.0.{index}"))
            .ToArray());

        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(16);

        Assert.Equal(16, probe.Calls.Count);
        Assert.Equal(16, probe.MaximumActive);

        probe.Calls[0].Complete(success: true, latencyMs: 5);
        await probe.WaitForCallsAsync(17);

        Assert.Equal(16, probe.MaximumActive);
    }

    [Fact]
    public async Task Close_CancelsGenerationAndIgnoresLateCompletion()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        var publications = new List<FleetMonitorSnapshot>();
        using var monitor = CreateMonitor(probe, clock, snapshot => publications.Add(snapshot));
        monitor.UpdateInventory([Entry("N100AA", "SN-100", "10.0.0.1")]);
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(1);
        int publishedBeforeClose = publications.Count;

        monitor.Close();
        probe.Calls[0].Complete(success: true, latencyMs: 9);
        await Task.Delay(25);
        clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(25);

        Assert.False(monitor.IsOpen);
        Assert.Equal(publishedBeforeClose, publications.Count);
        Assert.Single(probe.Calls);
    }

    [Fact]
    public async Task Reopen_DiscardsPriorStatusAndStartsFreshGeneration()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory([Entry("N100AA", "SN-100", "10.0.0.1")]);
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(1);
        probe.Calls[0].Complete(success: true, latencyMs: 11);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Online);

        monitor.Close();
        monitor.Open();

        Assert.Equal(FleetReachabilityStatus.Unknown, monitor.CurrentSnapshot.Rows[0].Status);
        Assert.Null(monitor.CurrentSnapshot.Rows[0].LatencyMs);

        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(2);
        Assert.Equal(FleetReachabilityStatus.Checking, monitor.CurrentSnapshot.Rows[0].Status);
    }

    [Fact]
    public async Task SuccessAndFailures_UseCurrentFleetCadenceAndResetFailureTier()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory([Entry("N100AA", "SN-100", "10.0.0.1")]);
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(1);

        probe.Calls[0].Complete(success: true, latencyMs: 7);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Online);
        await AssertNoNewCallBeforeAsync(clock, probe, TimeSpan.FromSeconds(14.75), 1);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(2);

        var failureDelays = new[] { 10, 30, 60, 120, 300, 900, 900 };
        for (int index = 0; index < failureDelays.Length; index++)
        {
            probe.Calls[index + 1].Complete(success: false);
            await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Offline);
            int expectedCalls = index + 2;
            await AssertNoNewCallBeforeAsync(
                clock,
                probe,
                TimeSpan.FromSeconds(failureDelays[index] - 0.25),
                expectedCalls);
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await probe.WaitForCallsAsync(expectedCalls + 1);
        }

        probe.Calls[^1].Complete(success: true, latencyMs: 8);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Online);
        clock.Advance(TimeSpan.FromSeconds(15));
        await probe.WaitForCallsAsync(failureDelays.Length + 3);
        probe.Calls[^1].Complete(success: false);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Offline);
        clock.Advance(TimeSpan.FromSeconds(10));
        await probe.WaitForCallsAsync(failureDelays.Length + 4);
    }

    [Fact]
    public async Task InventoryRefresh_RetainsUnchangedTargetAndIgnoresRemovedTargetCompletion()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory(
        [
            Entry("N100AA", "SN-100", "10.0.0.1"),
            Entry("N200AA", "SN-200", "10.0.0.2")
        ]);
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(2);
        probe.Find("10.0.0.1").Complete(success: true, latencyMs: 21);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Status == FleetReachabilityStatus.Online);

        monitor.UpdateInventory(
        [
            Entry("N100ZZ", "SN-999", "10.0.0.1", assetId: "A-9"),
            Entry("N300AA", "SN-300", "10.0.0.3")
        ]);

        Assert.Equal(["N100ZZ", "N300AA"], monitor.CurrentSnapshot.Rows.Select(row => row.Entry.Tail));
        Assert.Equal(FleetReachabilityStatus.Online, monitor.CurrentSnapshot.Rows[0].Status);
        Assert.Equal(21, monitor.CurrentSnapshot.Rows[0].LatencyMs);
        Assert.Equal(FleetReachabilityStatus.Unknown, monitor.CurrentSnapshot.Rows[1].Status);

        probe.Find("10.0.0.2").Complete(success: true, latencyMs: 99);
        await Task.Delay(25);
        Assert.DoesNotContain(monitor.CurrentSnapshot.Rows, row => row.Entry.Ip == "10.0.0.2");

        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForAddressAsync("10.0.0.3");
    }

    [Fact]
    public async Task ConnectorSuccessWinsAgainstOlderFleetCompletion()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory(
        [
            Entry("N100AA", "SN-100", "10.0.0.1"),
            Entry("N100AB", "SN-101", "10.0.0.1")
        ]);

        Assert.False(monitor.ObserveOnline("10.0.0.1", 44));
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(1);

        Assert.True(monitor.ObserveOnline("10.0.0.1", 12));
        Assert.All(monitor.CurrentSnapshot.Rows, row =>
        {
            Assert.Equal(FleetReachabilityStatus.Online, row.Status);
            Assert.Equal(12, row.LatencyMs);
        });

        probe.Calls[0].Complete(success: false);
        await Task.Delay(25);

        Assert.All(monitor.CurrentSnapshot.Rows, row =>
        {
            Assert.Equal(FleetReachabilityStatus.Online, row.Status);
            Assert.Equal(12, row.LatencyMs);
        });

        Assert.False(monitor.ObserveOnline("10.0.0.99", 1));
        clock.Advance(TimeSpan.FromSeconds(14.75));
        await Task.Delay(25);
        Assert.Single(probe.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(2);
    }

    [Fact]
    public async Task Checking_RetainsPriorOnlinePromotionButReopenClearsPromotion()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory(
        [
            Entry("FIRST", "SN-100", "10.0.0.1"),
            Entry("SECOND", "SN-200", "10.0.0.2")
        ]);
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(2);
        probe.Find("10.0.0.2").Complete(success: true, latencyMs: 3);
        probe.Find("10.0.0.1").Complete(success: false);
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Entry.Tail == "SECOND");

        clock.Advance(TimeSpan.FromSeconds(15));
        await probe.WaitForAddressCallCountAsync("10.0.0.2", 2);

        Assert.Equal("SECOND", monitor.CurrentSnapshot.Rows[0].Entry.Tail);
        Assert.Equal(FleetReachabilityStatus.Checking, monitor.CurrentSnapshot.Rows[0].Status);
        Assert.Equal(FleetReachabilityStatus.Online, monitor.CurrentSnapshot.Rows[0].CountedStatus);

        monitor.Close();
        monitor.Open();

        Assert.Equal(["FIRST", "SECOND"], monitor.CurrentSnapshot.Rows.Select(row => row.Entry.Tail));
        Assert.All(monitor.CurrentSnapshot.Rows, row => Assert.Equal(FleetReachabilityStatus.Unknown, row.Status));
    }

    [Fact]
    public async Task RapidCloseReopen_KeepsOneMonitorLifetimeConcurrencyCap()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory(Enumerable.Range(1, 32)
            .Select(index => Entry($"N{index:000}AA", $"SN-{index:000}", $"10.0.1.{index}"))
            .ToArray());
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(16);

        monitor.Close();
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await Task.Delay(25);
        Assert.Equal(16, probe.Calls.Count);

        foreach (var oldCall in probe.Calls.Take(16))
        {
            oldCall.Complete(success: false);
        }

        await probe.WaitForCallsAsync(32);
        Assert.Equal(16, probe.MaximumActive);
    }

    [Fact]
    public void ClosedInventoryUpdate_IsTheSnapshotUsedByNextOpen()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        using var monitor = CreateMonitor(probe, clock);
        monitor.UpdateInventory([Entry("OLD", "SN-100", "10.0.0.1")]);
        monitor.UpdateInventory([Entry("LATEST", "SN-200", "10.0.0.2")]);

        monitor.Open();

        Assert.Single(monitor.CurrentSnapshot.Rows);
        Assert.Equal("LATEST", monitor.CurrentSnapshot.Rows[0].Entry.Tail);
        Assert.Equal(FleetReachabilityStatus.Unknown, monitor.CurrentSnapshot.Rows[0].Status);
    }

    [Fact]
    public async Task Dispose_IsIdempotentAndPreventsLatePublicationOrProbe()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        var publications = new List<FleetMonitorSnapshot>();
        var monitor = CreateMonitor(probe, clock, publications.Add);
        monitor.UpdateInventory([Entry("N100AA", "SN-100", "10.0.0.1")]);
        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await probe.WaitForCallsAsync(1);
        int countBeforeDispose = publications.Count;

        monitor.Dispose();
        monitor.Dispose();
        probe.Calls[0].Complete(success: true, latencyMs: 4);
        clock.Advance(TimeSpan.FromMinutes(30));
        await Task.Delay(25);

        Assert.Equal(countBeforeDispose, publications.Count);
        Assert.Single(probe.Calls);
    }

    [Fact(Timeout = 10_000)]
    public async Task ConcurrentInventoryRefresh_CannotPublishAnOlderSnapshotLast()
    {
        var clock = new FakeTimeProvider();
        var probe = new ControlledFleetPingProbe();
        var checkingEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseChecking = new ManualResetEventSlim();
        var publishedTails = new ConcurrentQueue<string>();
        using var monitor = CreateMonitor(probe, clock, snapshot =>
        {
            if (snapshot.Rows.Count == 1 &&
                snapshot.Rows[0].Entry.Tail == "OLD" &&
                snapshot.Rows[0].Status == FleetReachabilityStatus.Checking)
            {
                checkingEntered.TrySetResult();
                releaseChecking.Wait(TimeSpan.FromSeconds(3));
            }

            if (snapshot.Rows.Count == 1)
            {
                publishedTails.Enqueue(snapshot.Rows[0].Entry.Tail);
            }
        });
        monitor.UpdateInventory([Entry("OLD", "SN-100", "10.0.0.1")]);
        monitor.Open();

        var tick = Task.Run(() => clock.Advance(TimeSpan.FromMilliseconds(250)));
        await checkingEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var refresh = Task.Run(() =>
            monitor.UpdateInventory([Entry("NEW", "SN-200", "10.0.0.2")]));
        await Task.Delay(25);
        releaseChecking.Set();
        await Task.WhenAll(tick, refresh).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("NEW", publishedTails.Last());
        Assert.Equal("NEW", Assert.Single(monitor.CurrentSnapshot.Rows).Entry.Tail);
    }

    [Fact]
    public void RandomJitter_AlwaysStaysWithinTwelvePercent()
    {
        var jitter = new RandomFleetJitter();
        var baseline = TimeSpan.FromSeconds(100);

        for (int attempt = 0; attempt < 1_000; attempt++)
        {
            var result = jitter.Apply(baseline);
            Assert.InRange(result, TimeSpan.FromSeconds(88), TimeSpan.FromSeconds(112));
        }
    }

    private static FleetMonitor CreateMonitor(
        ControlledFleetPingProbe probe,
        FakeTimeProvider clock,
        Action<FleetMonitorSnapshot>? publish = null) =>
        new(probe, clock, new ExactFleetJitter(), publish ?? (_ => { }));

    private static TailEntry Entry(string tail, string serial, string ip, string assetId = "") =>
        new(tail, serial, ip, "Terminal", assetId);

    private static async Task AssertNoNewCallBeforeAsync(
        FakeTimeProvider clock,
        ControlledFleetPingProbe probe,
        TimeSpan advance,
        int expectedCalls)
    {
        clock.Advance(advance);
        await Task.Delay(25);
        Assert.Equal(expectedCalls, probe.Calls.Count);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for Fleet monitor state.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class ExactFleetJitter : IFleetJitter
    {
        public TimeSpan Apply(TimeSpan baseDelay) => baseDelay;
    }

    private sealed class ControlledFleetPingProbe : IFleetPingProbe
    {
        private readonly ConcurrentQueue<Call> _calls = new();
        private int _active;
        private int _maximumActive;

        public IReadOnlyList<Call> Calls => _calls.ToArray();
        public int MaximumActive => Volatile.Read(ref _maximumActive);

        public async Task<FleetPingReply> PingAsync(
            IPAddress address,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var call = new Call(address, timeout, cancellationToken);
            _calls.Enqueue(call);
            int active = Interlocked.Increment(ref _active);
            int observed;
            while (active > (observed = Volatile.Read(ref _maximumActive)))
            {
                if (Interlocked.CompareExchange(ref _maximumActive, active, observed) == observed)
                {
                    break;
                }
            }

            try
            {
                return await call.Completion.Task;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public Call Find(string ip) => Calls.Single(call => call.Address.Equals(IPAddress.Parse(ip)));

        public async Task WaitForCallsAsync(int expected) =>
            await WaitUntilAsync(() => Calls.Count >= expected);

        public async Task WaitForAddressAsync(string ip)
        {
            var address = IPAddress.Parse(ip);
            await WaitUntilAsync(() => Calls.Any(call => call.Address.Equals(address)));
        }

        public async Task WaitForAddressCallCountAsync(string ip, int expected)
        {
            var address = IPAddress.Parse(ip);
            await WaitUntilAsync(() => Calls.Count(call => call.Address.Equals(address)) >= expected);
        }

        internal sealed class Call
        {
            public Call(IPAddress address, TimeSpan timeout, CancellationToken cancellationToken)
            {
                Address = address;
                Timeout = timeout;
                CancellationToken = cancellationToken;
            }

            public IPAddress Address { get; }
            public TimeSpan Timeout { get; }
            public CancellationToken CancellationToken { get; }
            public TaskCompletionSource<FleetPingReply> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Complete(bool success, long latencyMs = 0) =>
                Completion.TrySetResult(new FleetPingReply(success, latencyMs));
        }
    }
}
