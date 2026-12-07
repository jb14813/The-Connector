using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp.CopyStations;
using Xunit;

namespace TheConnectorApp.Tests;

// Covers only what Copy adds to the engine. Fleet cadence, backoff,
// concurrency, cancellation and sequencing are covered by FleetMonitorTests,
// which now run against the same base class.
public sealed class ReachabilityMonitorTests
{
    [Fact]
    public async Task InventoryOrder_KeepsRowsInInventoryOrderAfterOnlineResult()
    {
        var clock = new FakeTimeProvider();
        var probe = new ImmediateProbe(ip => ip.ToString() == "10.0.0.2"); // only the SECOND row is online
        using var monitor = new ReachabilityMonitor<CopyStationEntry>(
            probe, clock, new ExactJitter(), entry => entry.Ip, ReachabilityRowOrder.InventoryOrder, _ => { });
        monitor.UpdateInventory(
        [
            Station("w1", "10.0.0.1"),
            Station("c1", "10.0.0.2"),
        ]);

        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[1].Status == FleetReachabilityStatus.Online);

        Assert.Equal(["w1", "c1"], monitor.CurrentSnapshot.Rows.Select(row => row.Entry.DeviceName));
        Assert.Equal(FleetReachabilityStatus.Offline, monitor.CurrentSnapshot.Rows[0].Status);
    }

    [Fact]
    public async Task OnlineFirst_PromotesOnlineRowsLikeFleet()
    {
        var clock = new FakeTimeProvider();
        var probe = new ImmediateProbe(ip => ip.ToString() == "10.0.0.2");
        using var monitor = new ReachabilityMonitor<CopyStationEntry>(
            probe, clock, new ExactJitter(), entry => entry.Ip, ReachabilityRowOrder.OnlineFirst, _ => { });
        monitor.UpdateInventory([Station("w1", "10.0.0.1"), Station("c1", "10.0.0.2")]);

        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows[0].Entry.DeviceName == "c1");

        Assert.Equal(FleetReachabilityStatus.Online, monitor.CurrentSnapshot.Rows[0].Status);
    }

    [Fact]
    public async Task DuplicateIps_ProbeOncePerInterval()
    {
        var clock = new FakeTimeProvider();
        var probe = new ImmediateProbe(_ => true);
        using var monitor = new ReachabilityMonitor<CopyStationEntry>(
            probe, clock, new ExactJitter(), entry => entry.Ip, ReachabilityRowOrder.InventoryOrder, _ => { });
        monitor.UpdateInventory([Station("a", "10.0.0.9"), Station("b", "10.0.0.9")]);

        monitor.Open();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await WaitUntilAsync(() => monitor.CurrentSnapshot.Rows.All(row => row.Status == FleetReachabilityStatus.Online));

        Assert.Equal(1, probe.CallCount);
    }

    private static CopyStationEntry Station(string name, string ip) =>
        new("SGU", "St. George, UT", "Copy station", name, ip, "VNC");

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Timed out waiting for monitor state.");
            await Task.Delay(10);
        }
    }

    private sealed class ExactJitter : IFleetJitter
    {
        public TimeSpan Apply(TimeSpan baseDelay) => baseDelay;
    }

    private sealed class ImmediateProbe(Func<IPAddress, bool> isOnline) : IFleetPingProbe
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);

        public Task<FleetPingReply> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new FleetPingReply(isOnline(address), 5));
        }
    }
}
