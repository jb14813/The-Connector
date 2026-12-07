namespace TheConnectorApp;

// Phase-based predicate for "this tab is doing network work and its IP override
// must not be cleared, and SelectTail must not be called on its context."
// Spec: docs/superpowers/specs/2026-04-27-live-tail-ip-edit-design.md.
//
// 2026-05-10 (v7.0.4): callers now AND this with !ActiveContext.IsSelectionLocked
// (belt and suspenders — IsSelectionLocked picks up active connection attempts
// and SSH module flags; this picks up phase-only states). The earlier "IsSelectionLocked
// is NOT sufficient because it misses Recovering" rationale is no longer true:
// IsAutoRecovering has been part of IsSelectionLocked since 2026-04-27. Keep
// this predicate for phase-only protection of the v6.7.0 preserve-session-
// across-reconnect invariant; it remains the sole gate on background passive
// refresh, which never consults IsSelectionLocked.
internal static class IpRefreshProtection
{
    public static bool IsProtected(ConnectionPhase phase) =>
        phase is ConnectionPhase.Pinging
              or ConnectionPhase.Connecting
              or ConnectionPhase.Connected
              or ConnectionPhase.Recovering;
}
