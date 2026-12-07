namespace TheConnectorApp;

// Fleet Tracker = the generic companion bound to TailEntry, the Fleet panel,
// the "F" tab, and Fleet's online-first monitor. Behavior is unchanged from
// v7.9.1; only the mechanics moved to CompanionController<TEntry>.
internal sealed class FleetTrackerController : CompanionController<TailEntry>
{
    // Typed handle kept on the derived class: Form1FleetIntegrationTests reads
    // `_monitor` by reflection and asserts its exact type is FleetMonitor.
    private readonly FleetMonitor _monitor;

    public FleetTrackerController(Form owner, CompanionDockCoordinator? dock = null)
        : this(
            owner,
            new FleetTrackerForm(),
            new FleetTrackerTabForm("Fleet Tracker", "Fleet"), // v7.11.5: the strip shows the word vertically
            new SystemFleetPingProbe(),
            TimeProvider.System,
            new RandomFleetJitter(),
            dock)
    {
    }

    internal FleetTrackerController(
        Form owner,
        IFleetTrackerPanel panel,
        IFleetTrackerToggleTab tab,
        IFleetPingProbe probe,
        TimeProvider clock,
        IFleetJitter jitter,
        CompanionDockCoordinator? dock = null)
        : base(
            owner,
            panel,
            tab,
            publish => new FleetMonitor(probe, clock, jitter, publish),
            dock,
            "Fleet Tracker")
    {
        _monitor = (FleetMonitor)MonitorCore;
    }
}
