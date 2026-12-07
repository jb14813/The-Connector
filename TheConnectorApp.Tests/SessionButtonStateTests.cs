using TheConnectorApp;
using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests;

public class SessionButtonStateTests
{
    private static AppState MakeState(
        ConnectionPhase phase = ConnectionPhase.Idle,
        bool isWindowsTail = false,
        bool hasTail = true,
        bool onlineButNotReady = false,
        bool sshConnected = false,
        bool ccsSftpAvailable = false,
        bool ccsFtpAvailable = false,
        bool vncReady = false,
        RemoteCommandKind? runningRemoteCommand = null,
        bool quickLinksBusy = false)
        => new AppState(phase, isWindowsTail, hasTail, onlineButNotReady,
            sshConnected, ccsSftpAvailable, ccsFtpAvailable, vncReady,
            runningRemoteCommand, quickLinksBusy);

    // ── Idle state ──────────────────────────────────────────────────

    [Fact]
    public void Idle_ActionIsPing()
    {
        var bs = SessionButtonState.Compute(MakeState(), isPinging: false);
        Assert.Equal(ActionButtonMode.Ping, bs.ActionMode);
        Assert.True(bs.ActionEnabled);
    }

    [Fact]
    public void Idle_AllSessionButtonsHidden()
    {
        var bs = SessionButtonState.Compute(MakeState(), isPinging: false);
        Assert.False(bs.VncVisible);
        Assert.False(bs.SfcsVisible);
        Assert.False(bs.ShellVisible);
        Assert.False(bs.CcsFtpVisible);
        Assert.False(bs.CcsShellVisible);
        Assert.False(bs.RouterVisible);
    }

    // ── Pinging state ───────────────────────────────────────────────

    [Fact]
    public void Pinging_ActionIsStop()
    {
        var bs = SessionButtonState.Compute(MakeState(), isPinging: true);
        Assert.Equal(ActionButtonMode.Stop, bs.ActionMode);
        Assert.True(bs.ActionEnabled);
    }

    [Fact]
    public void Pinging_AllSessionButtonsDisabled()
    {
        var bs = SessionButtonState.Compute(MakeState(), isPinging: true);
        Assert.False(bs.FtpEnabled);
        Assert.False(bs.VncEnabled);
        Assert.False(bs.SfcsEnabled);
        Assert.False(bs.ShellEnabled);
        Assert.False(bs.CcsFtpEnabled);
    }

    [Fact]
    public void Pinging_RouterEnabledWhenOnlineButNotReady()
    {
        var bs = SessionButtonState.Compute(
            MakeState(onlineButNotReady: true), isPinging: true);
        Assert.True(bs.RouterEnabled);
        Assert.True(bs.RouterVisible);
    }

    // ── Ready state ─────────────────────────────────────────────────

    [Fact]
    public void Ready_ActionIsConnect()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Ready), isPinging: false);
        Assert.Equal(ActionButtonMode.Connect, bs.ActionMode);
    }

    [Fact]
    public void Ready_FtpHiddenUntilConnectedForNonWindows()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Ready, isWindowsTail: false), isPinging: false);
        Assert.False(bs.FtpEnabled);
        Assert.False(bs.FtpVisible);
    }

    [Fact]
    public void Ready_FtpHiddenForWindows()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Ready, isWindowsTail: true), isPinging: false);
        Assert.False(bs.FtpVisible);
    }

    [Fact]
    public void Ready_RouterEnabled()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Ready), isPinging: false);
        Assert.True(bs.RouterEnabled);
        Assert.True(bs.RouterVisible);
    }

    // ── Connected state ─────────────────────────────────────────────

    [Fact]
    public void Connected_ActionIsDisconnect()
    {
        var bs = SessionButtonState.Compute(
            MakeState(sshConnected: true), isPinging: false);
        Assert.Equal(ActionButtonMode.Disconnect, bs.ActionMode);
    }

    [Fact]
    public void Connected_AllSessionButtonsVisible()
    {
        var bs = SessionButtonState.Compute(
            MakeState(sshConnected: true), isPinging: false);
        Assert.True(bs.VncVisible);
        Assert.True(bs.SfcsVisible);
        Assert.True(bs.ShellVisible);
        Assert.True(bs.CcsFtpVisible);
        Assert.True(bs.CcsShellVisible);
        Assert.True(bs.CcsRebootVisible);
        Assert.True(bs.SfcsRebootVisible);
        Assert.True(bs.ShutdownVisible);
        Assert.True(bs.RebootVisible);
    }

    [Fact]
    public void Connected_VncEnabledOnlyWhenReady()
    {
        var notReady = SessionButtonState.Compute(
            MakeState(sshConnected: true, vncReady: false), isPinging: false);
        Assert.False(notReady.VncEnabled);

        var ready = SessionButtonState.Compute(
            MakeState(sshConnected: true, vncReady: true), isPinging: false);
        Assert.True(ready.VncEnabled);
    }

    [Fact]
    public void Connected_CcsShellEnabledOnlyWhenSftpAvailable()
    {
        var noSftp = SessionButtonState.Compute(
            MakeState(sshConnected: true, ccsSftpAvailable: false), isPinging: false);
        Assert.False(noSftp.CcsShellEnabled);

        var withSftp = SessionButtonState.Compute(
            MakeState(sshConnected: true, ccsSftpAvailable: true), isPinging: false);
        Assert.True(withSftp.CcsShellEnabled);
    }

    [Fact]
    public void Connected_CcsRebootEnabledWhenSftpAvailableAndNotRunning()
    {
        var bs = SessionButtonState.Compute(
            MakeState(sshConnected: true, ccsSftpAvailable: true),
            isPinging: false);
        Assert.True(bs.CcsRebootEnabled);
        Assert.True(bs.SfcsRebootEnabled);
        Assert.True(bs.ShutdownEnabled);
        Assert.True(bs.RebootEnabled);
    }

    [Fact]
    public void Connected_SfcsRestartDisablesOnlySfcsRestart()
    {
        var bs = SessionButtonState.Compute(
            MakeState(
                sshConnected: true,
                ccsSftpAvailable: true,
                runningRemoteCommand: RemoteCommandKind.SfcsRestart),
            isPinging: false);
        Assert.True(bs.CcsRebootEnabled);
        Assert.False(bs.SfcsRebootEnabled);
        Assert.True(bs.ShutdownEnabled);
        Assert.True(bs.RebootEnabled);
    }

    [Fact]
    public void Connected_CcsRestartDisablesOnlyCcsRestart()
    {
        var bs = SessionButtonState.Compute(
            MakeState(
                sshConnected: true,
                ccsSftpAvailable: true,
                runningRemoteCommand: RemoteCommandKind.CcsRestart),
            isPinging: false);

        Assert.False(bs.CcsRebootEnabled);
        Assert.True(bs.SfcsRebootEnabled);
        Assert.True(bs.ShutdownEnabled);
        Assert.True(bs.RebootEnabled);
    }

    // ── Recovering state ────────────────────────────────────────────

    [Fact]
    public void Recovering_ActionIsDisconnect()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Recovering), isPinging: false);
        Assert.Equal(ActionButtonMode.Disconnect, bs.ActionMode);
        Assert.True(bs.ActionEnabled);
    }

    // ── Connecting state ───────────────────────────────────────────

    [Fact]
    public void Connecting_ActionDisabled_AllSessionButtonsDisabled()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Connecting), isPinging: false);
        Assert.Equal(ActionButtonMode.Disconnect, bs.ActionMode);
        Assert.False(bs.ActionEnabled);
        Assert.False(bs.VncEnabled);
        Assert.False(bs.SfcsEnabled);
        Assert.False(bs.ShellEnabled);
        Assert.False(bs.CcsFtpEnabled);
        Assert.False(bs.RouterEnabled);
    }

    // ── Disconnected state ──────────────────────────────────────────

    [Fact]
    public void Disconnected_ActionIsPing_SessionButtonsDisabled()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Disconnected), isPinging: false);
        Assert.Equal(ActionButtonMode.Ping, bs.ActionMode);
        Assert.False(bs.VncVisible);
        Assert.False(bs.CcsFtpVisible);
    }

    // ── Recovering state ────────────────────────────────────────────

    [Fact]
    public void Recovering_AllSessionButtonsDisabled()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Recovering), isPinging: false);
        Assert.False(bs.RouterEnabled);
        Assert.False(bs.FtpEnabled);
        Assert.False(bs.VncEnabled);
        Assert.False(bs.SfcsEnabled);
        Assert.False(bs.ShellEnabled);
        Assert.False(bs.CcsFtpEnabled);
        Assert.False(bs.CcsShellEnabled);
        Assert.False(bs.CcsRebootEnabled);
    }

    // ── Invalid IP ─────────────────────────────────────────────────

    [Fact]
    public void Idle_InvalidIp_DisablesAction()
    {
        var bs = SessionButtonState.Compute(MakeState(hasTail: true), isPinging: false, hasValidIp: false);
        Assert.False(bs.ActionEnabled);
    }

    [Fact]
    public void Idle_NoTailSelected_InvalidIpIrrelevant()
    {
        var bs = SessionButtonState.Compute(MakeState(hasTail: false), isPinging: false, hasValidIp: false);
        // No tail selected — hasValidIp:false passed but the caller passes true when no tail
        // In practice the caller passes hasValidIp: _currentTargetIp is not null || _currentTailEntry is null
        // So this scenario won't happen. Test the Compute contract directly:
        Assert.False(bs.ActionEnabled); // hasValidIp=false → disabled regardless
    }

    [Fact]
    public void Idle_ValidIp_ActionEnabled()
    {
        var bs = SessionButtonState.Compute(MakeState(hasTail: true), isPinging: false, hasValidIp: true);
        Assert.True(bs.ActionEnabled);
    }

    // ── Copy stations (v7.11.0) ─────────────────────────────────────

    [Fact]
    public void CopyStation_Connected_ShowsDisconnectVncAndShell()
    {
        // v7.11.8: VNC goes straight to the station, so it does not wait for
        // the SSH tunnel's VNC forward (vncReady: false).
        var bs = SessionButtonState.Compute(
            MakeState(sshConnected: true, ccsSftpAvailable: true, vncReady: false),
            isPinging: false, isCopyStation: true);

        Assert.Equal(ActionButtonMode.Disconnect, bs.ActionMode);
        Assert.True(bs.ActionEnabled);
        Assert.True(bs.VncVisible);
        Assert.True(bs.VncEnabled);
        Assert.True(bs.ShellVisible);
        Assert.True(bs.ShellEnabled);
        AssertCopyStationToolsHidden(bs, "connected");
    }

    [Fact]
    public void CopyStation_Ready_ShowsConnectAndVncBeforeAnySshConnection()
    {
        var bs = SessionButtonState.Compute(
            MakeState(phase: ConnectionPhase.Ready), isPinging: false, isCopyStation: true);

        Assert.Equal(ActionButtonMode.Connect, bs.ActionMode);
        Assert.True(bs.ActionEnabled);
        Assert.True(bs.VncVisible);
        Assert.True(bs.VncEnabled);
        Assert.False(bs.ShellVisible);
        Assert.False(bs.ShellEnabled);
        AssertCopyStationToolsHidden(bs, "ready");
    }

    [Fact]
    public void CopyStation_VncFollowsTheRouterRule()
    {
        // v7.11.8: on a copy station VNC takes Router's slot and its rule:
        // shown and enabled exactly when an aircraft tab's Router would be.
        var cases = new (string Label, AppState State, bool IsPinging)[]
        {
            ("idle", MakeState(), false),
            ("pinging", MakeState(), true),
            ("pinging, online but not ready", MakeState(onlineButNotReady: true), true),
            ("ready", MakeState(phase: ConnectionPhase.Ready), false),
            ("connecting", MakeState(phase: ConnectionPhase.Connecting), false),
            ("recovering", MakeState(phase: ConnectionPhase.Recovering, sshConnected: true), false),
            ("connected", MakeState(sshConnected: true), false),
        };

        foreach (var (label, state, isPinging) in cases)
        {
            var aircraft = SessionButtonState.Compute(state, isPinging);
            var copy = SessionButtonState.Compute(state, isPinging, isCopyStation: true);
            Assert.True(aircraft.RouterVisible == copy.VncVisible, $"{label}: VNC visibility differs from Router's");
            Assert.True(aircraft.RouterEnabled == copy.VncEnabled, $"{label}: VNC enabled state differs from Router's");
        }
    }

    [Fact]
    public void CopyStation_WindowsWorkstation_NeverShowsVnc()
    {
        var cases = new (string Label, AppState State, bool IsPinging)[]
        {
            ("pinging, online but not ready", MakeState(onlineButNotReady: true, isWindowsTail: true), true),
            ("ready for RDP", MakeState(phase: ConnectionPhase.Ready, isWindowsTail: true), false),
        };

        foreach (var (label, state, isPinging) in cases)
        {
            var bs = SessionButtonState.Compute(state, isPinging, isCopyStation: true);
            Assert.False(bs.VncVisible, $"{label}: VNC is visible");
            Assert.False(bs.VncEnabled, $"{label}: VNC is enabled");
        }
    }

    [Fact]
    public void CopyStation_ShowsShellOnlyOnceConnected()
    {
        var cases = new (string Label, AppState State, bool IsPinging, bool Shown)[]
        {
            ("pinging, online but not ready", MakeState(onlineButNotReady: true), true, false),
            ("ready", MakeState(phase: ConnectionPhase.Ready), false, false),
            ("connecting", MakeState(phase: ConnectionPhase.Connecting), false, false),
            ("connected", MakeState(sshConnected: true), false, true),
        };

        foreach (var (label, state, isPinging, shown) in cases)
        {
            var bs = SessionButtonState.Compute(state, isPinging, isCopyStation: true);
            Assert.True(shown == bs.ShellVisible, $"{label}: Shell visible should be {shown}");
            Assert.True(shown == bs.ShellEnabled, $"{label}: Shell enabled should be {shown}");
        }
    }

    [Fact]
    public void CopyStation_SshOnly_KeepsVncInPlaceButDisabled()
    {
        // v7.11.9: a Remote Access SSH station has no VNC server. Its VNC
        // button stays where it is but disabled; Connect and Shell are unchanged.
        var cases = new (string Label, AppState State, bool IsPinging)[]
        {
            ("ready", MakeState(phase: ConnectionPhase.Ready), false),
            ("connected", MakeState(sshConnected: true), false),
        };

        foreach (var (label, state, isPinging) in cases)
        {
            var bs = SessionButtonState.Compute(state, isPinging, isCopyStation: true, isSshOnlyCopy: true);
            Assert.True(bs.VncVisible, $"{label}: VNC is hidden");
            Assert.False(bs.VncEnabled, $"{label}: VNC is enabled");
        }

        var connected = SessionButtonState.Compute(
            MakeState(sshConnected: true), isPinging: false, isCopyStation: true, isSshOnlyCopy: true);
        Assert.Equal(ActionButtonMode.Disconnect, connected.ActionMode);
        Assert.True(connected.ShellVisible);
        Assert.True(connected.ShellEnabled);
    }

    [Fact]
    public void CopyStation_NeverShowsRouterOrTheAircraftTools()
    {
        var cases = new (string Label, AppState State, bool IsPinging)[]
        {
            ("copy station answering", MakeState(phase: ConnectionPhase.Ready), false),
            ("Windows workstation answering", MakeState(phase: ConnectionPhase.Ready, isWindowsTail: true), false),
            ("pinging, online but not ready", MakeState(onlineButNotReady: true), true),
            ("connecting", MakeState(phase: ConnectionPhase.Connecting), false),
            ("recovering", MakeState(phase: ConnectionPhase.Recovering, sshConnected: true), false),
            ("connected with CCS", MakeState(sshConnected: true, ccsSftpAvailable: true), false),
        };

        foreach (var (label, state, isPinging) in cases)
        {
            AssertCopyStationToolsHidden(SessionButtonState.Compute(state, isPinging, isCopyStation: true), label);
        }
    }

    [Fact]
    public void Aircraft_Connected_StillShowsRouterAndEveryTool()
    {
        var bs = SessionButtonState.Compute(MakeState(sshConnected: true), isPinging: false);

        Assert.True(bs.RouterVisible);
        Assert.True(bs.FtpVisible);
        Assert.True(bs.SfcsVisible);
        Assert.True(bs.ShellVisible);
        Assert.True(bs.ShutdownVisible);
        Assert.True(bs.RebootVisible);
    }

    // Every button a Copy tab must never offer: hidden and disabled. Shell is
    // offered once connected (v7.11.8), so its own test covers it.
    private static void AssertCopyStationToolsHidden(SessionButtonState bs, string label)
    {
        var tools = new (string Name, bool Visible, bool Enabled)[]
        {
            ("Router", bs.RouterVisible, bs.RouterEnabled),
            ("FTP", bs.FtpVisible, bs.FtpEnabled),
            ("SFCS", bs.SfcsVisible, bs.SfcsEnabled),
            ("CCS-FTP", bs.CcsFtpVisible, bs.CcsFtpEnabled),
            ("CCS-Shell", bs.CcsShellVisible, bs.CcsShellEnabled),
            ("CCS-Reboot", bs.CcsRebootVisible, bs.CcsRebootEnabled),
            ("SFCS-Reboot", bs.SfcsRebootVisible, bs.SfcsRebootEnabled),
            ("Shutdown", bs.ShutdownVisible, bs.ShutdownEnabled),
            ("Reboot", bs.RebootVisible, bs.RebootEnabled),
        };

        foreach (var tool in tools)
        {
            Assert.False(tool.Visible, $"{label}: {tool.Name} is visible");
            Assert.False(tool.Enabled, $"{label}: {tool.Name} is enabled");
        }
    }
}
