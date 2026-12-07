namespace TheConnectorApp;

/// <summary>
/// Pure decision predicates for the AutoRefresh reload mode (2026-06-09 spec
/// §3.2). Static policy class (IpRefreshProtection pattern) so the gate matrix
/// is unit-testable without constructing Form1.
/// </summary>
internal static class AutoRefreshGates
{
    /// <summary>
    /// Gate 1 repaint: a live session sets Form1.IsSelectionLocked, which makes
    /// RefreshTailDropdown early-return (Form1.cs:648) — review C2. Only
    /// AutoRefresh forces past it: Manual is already CanRefreshCsv-gated to
    /// unlocked states and Startup runs before any lock exists, so forcing
    /// only here keeps those paths byte-for-byte.
    /// </summary>
    public static bool ForceDropdownRebuild(TailReloadMode mode) =>
        mode == TailReloadMode.AutoRefresh;

    /// <summary>
    /// Gate 2 re-resolution: Manual always runs it (its call sites pre-gate via
    /// CanRefreshCsv); AutoRefresh only when the active tab is not in a
    /// protected phase, so the background poll never touches a live/recovering
    /// session's IP or identity (spec G2).
    /// </summary>
    public static bool RunActiveTabReResolution(TailReloadMode mode, ConnectionPhase phase) =>
        mode == TailReloadMode.ManualActiveTabApply
        || (mode == TailReloadMode.AutoRefresh && !IpRefreshProtection.IsProtected(phase));

    /// <summary>
    /// Gate 2 collision branch: switching tabs steals focus, so only the
    /// user-initiated manual refresh may do it (review M3). The silent poll
    /// leaves the user where they are and skips the re-resolution entirely —
    /// assigning the colliding IP in place would create two tabs on one IP.
    /// </summary>
    public static bool AllowCollisionSwitchTab(TailReloadMode mode) =>
        mode == TailReloadMode.ManualActiveTabApply;
}
