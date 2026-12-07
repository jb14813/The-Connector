namespace TheConnectorApp;

/// <summary>
/// Outcome of a VNC or RDP launch attempt. Returned by LaunchModule.LaunchVnc
/// and RdpModule.Launch so callers can distinguish a real launch from a user
/// decline or a process-start failure.
/// </summary>
internal enum LaunchResult
{
    /// <summary>External viewer/client process started successfully.</summary>
    Launched,
    /// <summary>User declined a soft-confirm dialog (e.g. "already launched, launch again?").</summary>
    SkippedByUser,
    /// <summary>Launch failed — missing credentials, file generation error, or process-start failure.</summary>
    Failed,
}
