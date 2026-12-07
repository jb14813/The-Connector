// v7.9.2: FleetMonitor's snapshot/row records became the generic
// ReachabilitySnapshot<TEntry>/ReachabilityRow<TEntry>. These aliases keep
// every existing Fleet call site and test compiling byte-for-byte.
global using FleetMonitorSnapshot = TheConnectorApp.ReachabilitySnapshot<TheConnectorApp.TailEntry>;
global using FleetRowSnapshot = TheConnectorApp.ReachabilityRow<TheConnectorApp.TailEntry>;
