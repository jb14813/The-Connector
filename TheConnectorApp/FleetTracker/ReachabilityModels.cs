namespace TheConnectorApp;

// Row ordering policy for a monitor's published snapshot. Fleet promotes
// online rows to the top; Copy keeps the parser's location grouping intact.
internal enum ReachabilityRowOrder
{
    InventoryOrder,
    OnlineFirst
}

// One inventory row plus its current probe state. Status is what the UI
// paints (Checking while a probe is in flight); CountedStatus is the last
// settled result used for online-first ordering.
internal sealed record ReachabilityRow<TEntry>(
    TEntry Entry,
    FleetReachabilityStatus Status,
    FleetReachabilityStatus CountedStatus,
    long? LatencyMs) where TEntry : class;

// Immutable, sequence-numbered snapshot. Sequence lets the UI drop a stale
// snapshot that was queued behind a newer one.
internal sealed record ReachabilitySnapshot<TEntry>(
    IReadOnlyList<ReachabilityRow<TEntry>> Rows,
    long Sequence = 0) where TEntry : class
{
    public static ReachabilitySnapshot<TEntry> Empty { get; } = new(Array.Empty<ReachabilityRow<TEntry>>());
}
