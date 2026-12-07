namespace TheConnectorApp;

// Fleet's monitor is the generic engine bound to TailEntry with Fleet's
// online-first ordering. Kept as its own sealed type so Form1 tests can still
// reflect the controller's `_monitor` field as a FleetMonitor.
internal sealed class FleetMonitor : ReachabilityMonitor<TailEntry>
{
    public FleetMonitor(
        IFleetPingProbe probe,
        TimeProvider clock,
        IFleetJitter jitter,
        Action<FleetMonitorSnapshot> publish)
        : base(probe, clock, jitter, static entry => entry.Ip, ReachabilityRowOrder.OnlineFirst, publish)
    {
    }
}
