using TheConnectorApp.Modules;

namespace TheConnectorApp;

/// <summary>
/// Pure data describing how each session button should appear.
/// Computed by <see cref="SessionButtonState.Compute"/> from app state,
/// applied to the actual WinForms controls by Form1.UpdateSessionButtons.
/// </summary>
internal sealed record SessionButtonState
{
    // Visibility
    public bool RouterVisible { get; init; }
    public bool FtpVisible { get; init; }
    public bool VncVisible { get; init; }
    public bool SfcsVisible { get; init; }
    public bool ShellVisible { get; init; }
    public bool CcsFtpVisible { get; init; }
    public bool CcsShellVisible { get; init; }
    public bool CcsRebootVisible { get; init; }
    public bool SfcsRebootVisible { get; init; }
    public bool ShutdownVisible { get; init; }
    public bool RebootVisible { get; init; }

    // Enabled
    public bool ActionEnabled { get; init; }
    public bool RouterEnabled { get; init; }
    public bool FtpEnabled { get; init; }
    public bool VncEnabled { get; init; }
    public bool SfcsEnabled { get; init; }
    public bool ShellEnabled { get; init; }
    public bool CcsFtpEnabled { get; init; }
    public bool CcsShellEnabled { get; init; }
    public bool CcsRebootEnabled { get; init; }
    public bool SfcsRebootEnabled { get; init; }
    public bool ShutdownEnabled { get; init; }
    public bool RebootEnabled { get; init; }

    // Action button mode
    public ActionButtonMode ActionMode { get; init; }

    /// <summary>
    /// Pure function: derives button state from application state.
    /// No WinForms dependency — fully unit-testable.
    /// </summary>
    public static SessionButtonState Compute(
        AppState state,
        bool isPinging,
        bool hasValidIp = true,
        bool isCopyStation = false,
        bool isSshOnlyCopy = false)
    {
        var buttons = ComputeCore(state, isPinging, hasValidIp);
        return isCopyStation ? ForCopyStation(buttons, state, isSshOnlyCopy) : buttons;
    }

    // 2026-09-10 (v7.11.0): a copy station has no router and none of the
    // aircraft tools, so its tab keeps only the action button (Ping / Connect /
    // Disconnect), VNC and, once connected over SSH, Shell (v7.11.8). Hidden
    // buttons are disabled as well.
    private static SessionButtonState ForCopyStation(SessionButtonState buttons, AppState state, bool isSshOnly)
    {
        // v7.11.8: VNC opens straight to the station, so it works like Router,
        // whose slot it takes: usable once the station answers, with or without
        // an SSH session. A Windows workstation is reached by RDP only.
        // v7.11.9: an SSH-only station (Remote Access SSH) has no VNC server, so
        // its VNC button keeps its place but stays disabled.
        bool directVnc = !state.IsWindowsTail;
        return buttons with
        {
            VncVisible = directVnc && buttons.RouterVisible,
            VncEnabled = directVnc && !isSshOnly && buttons.RouterEnabled,
            RouterVisible = false, RouterEnabled = false,
            FtpVisible = false, FtpEnabled = false,
            SfcsVisible = false, SfcsEnabled = false,
            CcsFtpVisible = false, CcsFtpEnabled = false,
            CcsShellVisible = false, CcsShellEnabled = false,
            CcsRebootVisible = false, CcsRebootEnabled = false,
            SfcsRebootVisible = false, SfcsRebootEnabled = false,
            ShutdownVisible = false, ShutdownEnabled = false,
            RebootVisible = false, RebootEnabled = false,
        };
    }

    private static SessionButtonState ComputeCore(
        AppState state,
        bool isPinging,
        bool hasValidIp)
    {
        bool isConnected = state.SshConnected;
        bool isReady = state.Phase == ConnectionPhase.Ready;
        bool windowsMode = state.IsWindowsTail;
        bool isOnlineAwaitingReady = state.OnlineButNotReady && !isReady && !isConnected;

        // Visibility (same for all branches)
        bool routerVis = isOnlineAwaitingReady || isReady || isConnected;
        bool ftpVis = !windowsMode && isConnected;
        bool connVis = isConnected;

        if (isPinging)
        {
            return new SessionButtonState
            {
                RouterVisible = routerVis, FtpVisible = ftpVis,
                VncVisible = connVis, SfcsVisible = connVis, ShellVisible = connVis,
                CcsFtpVisible = connVis, CcsShellVisible = connVis, CcsRebootVisible = connVis,
                SfcsRebootVisible = connVis, ShutdownVisible = connVis, RebootVisible = connVis,
                ActionEnabled = true, ActionMode = ActionButtonMode.Stop,
                RouterEnabled = isOnlineAwaitingReady,
                FtpEnabled = false, VncEnabled = false, SfcsEnabled = false, ShellEnabled = false,
                CcsFtpEnabled = false, CcsShellEnabled = false, CcsRebootEnabled = false,
                SfcsRebootEnabled = false, ShutdownEnabled = false, RebootEnabled = false,
            };
        }

        if (state.Phase == ConnectionPhase.Connecting)
        {
            return new SessionButtonState
            {
                RouterVisible = routerVis, FtpVisible = ftpVis,
                VncVisible = connVis, SfcsVisible = connVis, ShellVisible = connVis,
                CcsFtpVisible = connVis, CcsShellVisible = connVis, CcsRebootVisible = connVis,
                SfcsRebootVisible = connVis, ShutdownVisible = connVis, RebootVisible = connVis,
                ActionEnabled = false, ActionMode = ActionButtonMode.Disconnect,
                RouterEnabled = false,
                FtpEnabled = false, VncEnabled = false, SfcsEnabled = false, ShellEnabled = false,
                CcsFtpEnabled = false, CcsShellEnabled = false, CcsRebootEnabled = false,
                SfcsRebootEnabled = false, ShutdownEnabled = false, RebootEnabled = false,
            };
        }

        if (state.Phase == ConnectionPhase.Recovering)
        {
            return new SessionButtonState
            {
                RouterVisible = routerVis, FtpVisible = ftpVis,
                VncVisible = connVis, SfcsVisible = connVis, ShellVisible = connVis,
                CcsFtpVisible = connVis, CcsShellVisible = connVis, CcsRebootVisible = connVis,
                SfcsRebootVisible = connVis, ShutdownVisible = connVis, RebootVisible = connVis,
                ActionEnabled = true, ActionMode = ActionButtonMode.Disconnect,
                RouterEnabled = false,
                FtpEnabled = false, VncEnabled = false, SfcsEnabled = false, ShellEnabled = false,
                CcsFtpEnabled = false, CcsShellEnabled = false, CcsRebootEnabled = false,
                SfcsRebootEnabled = false, ShutdownEnabled = false, RebootEnabled = false,
            };
        }

        if (isConnected)
        {
            var runningCommand = state.RunningRemoteCommand;
            return new SessionButtonState
            {
                RouterVisible = routerVis, FtpVisible = ftpVis,
                VncVisible = true, SfcsVisible = true, ShellVisible = true,
                CcsFtpVisible = true, CcsShellVisible = true, CcsRebootVisible = true,
                SfcsRebootVisible = true, ShutdownVisible = true, RebootVisible = true,
                ActionEnabled = true, ActionMode = ActionButtonMode.Disconnect,
                RouterEnabled = true,
                FtpEnabled = true,
                VncEnabled = state.VncReady,
                SfcsEnabled = true,
                ShellEnabled = true,
                CcsFtpEnabled = true,
                CcsShellEnabled = state.CcsSftpAvailable,
                CcsRebootEnabled = state.CcsSftpAvailable && runningCommand != RemoteCommandKind.CcsRestart,
                SfcsRebootEnabled = runningCommand != RemoteCommandKind.SfcsRestart,
                ShutdownEnabled = runningCommand != RemoteCommandKind.Shutdown,
                RebootEnabled = runningCommand != RemoteCommandKind.Restart,
            };
        }

        // Default: not connected, not pinging, not recovering
        return new SessionButtonState
        {
            RouterVisible = routerVis, FtpVisible = ftpVis,
            VncVisible = false, SfcsVisible = false, ShellVisible = false,
            CcsFtpVisible = false, CcsShellVisible = false, CcsRebootVisible = false,
            SfcsRebootVisible = false, ShutdownVisible = false, RebootVisible = false,
            ActionEnabled = hasValidIp, ActionMode = isReady ? ActionButtonMode.Connect : ActionButtonMode.Ping,
            RouterEnabled = isOnlineAwaitingReady || isReady,
            FtpEnabled = false,
            VncEnabled = false, SfcsEnabled = false, ShellEnabled = false,
            CcsFtpEnabled = false, CcsShellEnabled = false, CcsRebootEnabled = false,
            SfcsRebootEnabled = false, ShutdownEnabled = false, RebootEnabled = false,
        };
    }
}

internal enum ActionButtonMode
{
    Ping,
    Stop,
    Connect,
    Disconnect
}
