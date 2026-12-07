namespace TheConnectorApp.Services;

/// <summary>
/// Legacy API preserved as a thin shim over the v6.4.0 logging subsystem.
/// All calls route to app.log via <see cref="NetLog.App"/>. Retained so the
/// ~208 existing call sites across UI / settings / updater / startup code
/// don't need to be migrated in lockstep with the networking subsystems.
///
/// Networking call sites (SSH, Tunnel, VNC, CCS, FTP, IPC, Ping) are being
/// migrated to NetLog directly per the v6.4.0 phase plan — they will no
/// longer flow through this shim once their phase ships.
/// </summary>
internal static class AssistantLogger
{
    public static void Info(string message) => NetLog.App(NetLogLevel.Info, message, null);
    public static void Warn(string message) => NetLog.App(NetLogLevel.Warn, message, null);
    public static void Error(string message, Exception? ex = null) => NetLog.App(NetLogLevel.Error, message, ex);
}
