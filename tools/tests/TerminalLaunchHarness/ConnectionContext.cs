namespace TheConnectorApp;

// TEST ONLY: reference identity, not a coordinator/lifecycle reproduction.
// Real context creation, invalidation and disposal remain main-project xUnit tests.
internal sealed class ConnectionContext
{
    internal string Tail { get; } = "fixture";
    internal string TargetIp { get; } = "127.0.0.1";
}
