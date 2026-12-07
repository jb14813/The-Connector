namespace TheConnectorApp;

/// <summary>
/// Represents the current phase of the connection state machine.
/// </summary>
internal enum ConnectionPhase
{
    /// <summary>No tail selected or no operation in progress.</summary>
    Idle,
    /// <summary>ICMP ping + port check in progress.</summary>
    Pinging,
    /// <summary>Host reachable, port open, awaiting user Connect.</summary>
    Ready,
    /// <summary>SSH/RDP connection attempt in progress.</summary>
    Connecting,
    /// <summary>SSH session active.</summary>
    Connected,
    /// <summary>Session ended, no auto-recovery.</summary>
    Disconnected,
    /// <summary>Connection lost, auto-recovery attempting reconnect.</summary>
    Recovering
}

/// <summary>
/// Semantic status categories for coordinator → Form1 status updates.
/// Form1 maps these to presentation (Color, MessageBox style) — the coordinator
/// never dictates colors or UI details.
/// </summary>
internal enum StatusKind
{
    /// <summary>Normal informational status.</summary>
    Info,
    /// <summary>Error condition (connection failed, connection lost).</summary>
    Error,
    /// <summary>Recovery in progress — device online, checking port.</summary>
    CheckingSsh,
    /// <summary>Recovery in progress — device online, checking RDP port.</summary>
    CheckingRdp,
    /// <summary>Positive outcome (connected, ready).</summary>
    Success,
    /// <summary>Neutral/inactive state (disconnected, stopped).</summary>
    Disabled
}
