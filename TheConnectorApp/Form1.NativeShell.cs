using TheConnectorApp.NativeShell.Companion;

namespace TheConnectorApp;

public partial class Form1
{
    private static Task OpenNativeShellAsync(ConnectionContext context) =>
        context.ShellCompanion.PresentAsync(CancellationToken.None);

    private static void CloseNativeShell(ConnectionContext context) =>
        context.RevokeShellCompanion(ShellCompanionStopReason.ContextRemoved);

    private void DisposeNativeShellWindows()
    {
        foreach (var context in _contexts)
            context.RevokeShellCompanion(ShellCompanionStopReason.ApplicationExit);
    }
}
