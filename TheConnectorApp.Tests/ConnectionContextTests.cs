using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class ConnectionContextTests
{
    private static ConnectionContext CreateContext(IPingProbe? pingProbe = null)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var processLauncher = new ProcessLauncherModule(messaging, new TestProcessStarter().Start);
        var portManager = new PortManager();
        return new ConnectionContext(
            null,
            processLauncher,
            portManager,
            pingProbe: pingProbe ?? new ImmediateOfflinePingProbe());
    }

    [Fact]
    public void Create_AllModulesInitialized()
    {
        using var ctx = CreateContext();
        Assert.NotNull(ctx.CurrentState);
        Assert.Equal(ConnectionPhase.Idle, ctx.Phase);
        Assert.Null(ctx.Tail);
        Assert.False(ctx.IsPinging);
        Assert.False(ctx.IsConnecting);
        Assert.False(ctx.IsSelectionLocked);
        Assert.Equal(string.Empty, ctx.StatusText);
    }

    [Fact]
    public void CurrentTunnelPorts_NullBeforeConnect()
    {
        using var ctx = CreateContext();
        Assert.Null(ctx.CurrentTunnelPorts);
    }

    [Fact]
    public void SelectTail_StoresValuesAndPublishesState()
    {
        using var ctx = CreateContext();
        AppState? captured = null;
        ctx.StateChanged += s => captured = s;

        ctx.SelectTail("SN-123", "10.1.2.3", false);

        Assert.Equal("SN-123", ctx.Tail);
        Assert.Equal("10.1.2.3", ctx.TargetIp);
        Assert.False(ctx.IsWindowsTail);
        Assert.NotNull(captured);
        Assert.True(captured.HasTailSelected);
    }

    [Fact]
    public void SelectTail_InvalidIp_SetsTargetIpNull()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-999", "not-an-ip;calc", false);

        Assert.Equal("SN-999", ctx.Tail);
        Assert.Null(ctx.TargetIp);
    }

    [Fact]
    public void SelectTail_ValidIp_SetsTargetIp()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-100", "192.168.1.1", false);

        Assert.Equal("SN-100", ctx.Tail);
        Assert.Equal("192.168.1.1", ctx.TargetIp);
    }

    [Fact]
    public void StartPing_RdpCandidateDetectedAsSsh_UpdatesContextAndReadySnapshot()
    {
        using var ctx = CreateContext(
            new ImmediateProtocolPingProbe(sshReady: true, rdpReady: false));
        ctx.SelectTail("RDP-CANDIDATE", "192.0.2.101", isWindowsTail: true);
        var snapshots = new List<AppState>();
        ctx.StateChanged += snapshots.Add;

        ctx.StartPing();

        Assert.Equal(ConnectionPhase.Ready, ctx.Phase);
        Assert.False(ctx.IsWindowsTail);
        Assert.False(ctx.CurrentState.IsWindowsTail);
        Assert.DoesNotContain(
            snapshots,
            snapshot => snapshot.Phase == ConnectionPhase.Ready && snapshot.IsWindowsTail);
        Assert.Contains(
            snapshots,
            snapshot => snapshot.Phase == ConnectionPhase.Ready && !snapshot.IsWindowsTail);
    }

    [Fact]
    public void StartPing_ProtocolDetectionRemainsIsolatedPerConnectionContext()
    {
        using var sshContext = CreateContext(
            new ImmediateProtocolPingProbe(sshReady: true, rdpReady: false));
        using var rdpContext = CreateContext(
            new ImmediateProtocolPingProbe(sshReady: false, rdpReady: true));
        sshContext.SelectTail("SSH-WINNER", "192.0.2.102", isWindowsTail: true);
        rdpContext.SelectTail("RDP-WINNER", "192.0.2.103", isWindowsTail: true);

        sshContext.StartPing();
        rdpContext.StartPing();

        Assert.False(sshContext.IsWindowsTail);
        Assert.False(sshContext.CurrentState.IsWindowsTail);
        Assert.True(rdpContext.IsWindowsTail);
        Assert.True(rdpContext.CurrentState.IsWindowsTail);
    }

    [Theory]
    [InlineData(false, true, false, "SSH Ready")]
    [InlineData(true, true, false, "SSH Ready")]
    [InlineData(true, false, true, "RDP Ready")]
    public void StartPing_ReadyStatusIdentifiesTheDetectedConnectionProtocol(
        bool initiallyWindows, bool sshReady, bool rdpReady, string expectedStatus)
    {
        using var ctx = CreateContext(new ImmediateProtocolPingProbe(sshReady, rdpReady));
        ctx.SelectTail("TEST-TAIL", "192.0.2.104", initiallyWindows);
        var statuses = new List<(string Text, StatusKind Kind)>();
        ctx.StatusChanged += (text, kind) => statuses.Add((text, kind));

        ctx.StartPing();

        Assert.Equal(ConnectionPhase.Ready, ctx.Phase);
        Assert.Equal(expectedStatus, ctx.StatusText);
        Assert.Equal(StatusKind.Success, ctx.StatusKind);
        Assert.Equal((expectedStatus, StatusKind.Success), statuses[^1]);
        Assert.Equal(ActionButtonMode.Connect,
            SessionButtonState.Compute(ctx.CurrentState, ctx.IsPinging).ActionMode);
    }

    [Fact]
    public void SelectTailWithManualIpOverride_StoresOverride()
    {
        using var ctx = CreateContext();
        Assert.False(ctx.HasManualIpOverride);

        ctx.SelectTailWithManualIpOverride("SN-N1", "10.99.99.99", false);

        Assert.True(ctx.HasManualIpOverride);
        Assert.Equal("10.99.99.99", ctx.TargetIp);
    }

    [Fact]
    public void SelectTail_ClearsExistingOverride()
    {
        using var ctx = CreateContext();
        ctx.SelectTailWithManualIpOverride("SN-N1", "10.99.99.99", false);

        ctx.SelectTail("SN-N1", "10.0.0.5", false);

        Assert.False(ctx.HasManualIpOverride);
        Assert.Equal("10.0.0.5", ctx.TargetIp);
    }

    [Fact]
    public void SelectTail_DifferentTail_ClearsOverride()
    {
        using var ctx = CreateContext();
        ctx.SelectTailWithManualIpOverride("SN-N1", "10.99.99.99", false);

        ctx.SelectTail("SN-N2", "10.0.0.6", false);

        Assert.False(ctx.HasManualIpOverride);
    }

    [Fact]
    public void SelectTail_ClearsDurableDisplayState()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-N1", "10.0.0.5", false);
        ctx.StartPing();
        ctx.StopPing();
        Assert.Equal("Stopped", ctx.StatusText);

        ctx.SelectTail("SN-N2", "10.0.0.6", false);

        Assert.Equal(string.Empty, ctx.StatusText);
        Assert.Null(ctx.LastPingMs);
        Assert.False(ctx.IsAnimating);
    }

    [Fact]
    public void SelectTailWithManualIpOverride_ClearsDurableDisplayState()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-N1", "10.0.0.5", false);
        ctx.StartPing();
        ctx.StopPing();
        Assert.Equal("Stopped", ctx.StatusText);

        ctx.SelectTailWithManualIpOverride("SN-N1", "10.99.99.99", false);

        Assert.Equal(string.Empty, ctx.StatusText);
        Assert.Null(ctx.LastPingMs);
        Assert.False(ctx.IsAnimating);
    }

    [Fact]
    public void ClearTail_AlsoClearsOverride()
    {
        using var ctx = CreateContext();
        ctx.SelectTailWithManualIpOverride("SN-N1", "10.99.99.99", false);

        ctx.ClearTail();

        Assert.False(ctx.HasManualIpOverride);
        Assert.Null(ctx.Tail);
        Assert.Null(ctx.TargetIp);
    }

    [Fact]
    public void ClearTail_ResetsStoredValuesAndDurableState()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-123", "10.1.2.3", false);
        ctx.StartPing(); // sets durable status/animation state

        ctx.ClearTail();

        Assert.Null(ctx.Tail);
        Assert.Null(ctx.TargetIp);
        Assert.Equal(ConnectionPhase.Idle, ctx.Phase);
        // Durable display state must be cleared for blank-tab redraw
        Assert.Equal(string.Empty, ctx.StatusText);
        Assert.Null(ctx.LastPingMs);
        Assert.False(ctx.IsAnimating);
    }

    [Fact]
    public async Task LaunchFtp_WithoutSshConnection_ShowsConnectionRequired()
    {
        using var ctx = CreateContext();
        string? title = null;
        string? message = null;
        ctx.MessageRequested += (t, m, _) => { title = t; message = m; };
        ctx.SelectTail("SN-123", "10.1.2.3", false);

        await ctx.LaunchFtp("user", "pass");

        Assert.Equal("Connection Required", title);
        Assert.Contains("Start a connection first", message);
    }

    [Fact]
    public async Task LaunchCcsFtp_WithoutSshConnection_RelaysMessageAndCompletion()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-124", "10.1.2.4", false);
        var messages = new List<(string Title, string Message, MessageSeverity Severity)>();
        var snapshots = 0;
        ctx.MessageRequested += (title, message, severity) =>
            messages.Add((title, message, severity));
        ctx.StateChanged += _ => snapshots++;

        await ctx.LaunchCcsFtp("ccs-user", "ccs-password");

        Assert.Equal(
            [
                (
                    "Connection Required",
                    "Start a connection first (Ping -> Connect) before opening CCS-FTP.",
                    MessageSeverity.Info)
            ],
            messages);
        Assert.Equal(1, snapshots);
    }

    [Fact]
    public void Dispose_CancelsLifetimeAndIsSafeToCallTwice()
    {
        var ctx = CreateContext();
        ctx.SelectTail("SN-001", "1.2.3.4", false);
        var lifetimeToken = ctx.LifetimeToken;
        Assert.False(lifetimeToken.IsCancellationRequested);

        ctx.Dispose();
        ctx.Dispose(); // must not throw

        Assert.True(lifetimeToken.IsCancellationRequested);
    }

    [Fact]
    public void StartPing_TransitionsToPinging()
    {
        var pingProbe = new ImmediateOfflinePingProbe();
        using var ctx = CreateContext(pingProbe);
        ctx.SelectTail("SN-001", "1.2.3.4", false);

        var phases = new List<(ConnectionPhase from, ConnectionPhase to)>();
        ctx.PhaseTransitioned += (from, to) => phases.Add((from, to));

        ctx.StartPing();

        Assert.True(ctx.IsPinging);
        Assert.Contains(phases, p => p.to == ConnectionPhase.Pinging);
        Assert.Contains(("1.2.3.4", 1500), pingProbe.SendCalls);
    }

    [Fact]
    public async Task SuccessfulPing_ForwardsRealReachabilityObservation()
    {
        using var ctx = CreateContext(new ImmediateOnlinePingProbe());
        ctx.SelectTail("SN-001", "192.0.2.41", false);
        var observations = new List<(string Ip, long LatencyMs)>();
        ctx.PingReplyObserved += (ip, latencyMs) => observations.Add((ip, latencyMs));

        ctx.StartPing();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (ctx.Phase != ConnectionPhase.Ready && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(ConnectionPhase.Ready, ctx.Phase);
        Assert.Equal([("192.0.2.41", 41L)], observations);
    }

    [Fact]
    public void LaunchDirectVnc_OpensTheViewerAtTheStationOnTheVncPort()
    {
        var starter = new TestProcessStarter();
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        using var ctx = new ConnectionContext(
            null,
            new ProcessLauncherModule(messaging, starter.Start),
            new PortManager(),
            pingProbe: new ImmediateOfflinePingProbe());
        ctx.SelectTail("St. George, UT-Copy station", "192.0.2.61", isWindowsTail: false);

        ctx.LaunchDirectVnc("lab-secret", "lab", "Copy-Stations");

        var session = System.IO.File.ReadAllText(Assert.Single(starter.Calls).FileName);
        Assert.Contains("host=192.0.2.61", session);
        // Display :1, the same station port the SSH tunnel's VNC forward uses.
        Assert.Contains("port=5901", session);
        Assert.Contains("username=lab", session);
        Assert.Equal("VNC Launched", ctx.StatusText);
    }

    [Fact]
    public void StopPing_TransitionsToIdleAndSurfacesStatus()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-001", "1.2.3.4", false);
        ctx.StartPing();

        string? capturedStatusText = null;
        ctx.StatusChanged += (text, _) => capturedStatusText = text;

        ctx.StopPing();

        Assert.False(ctx.IsPinging);
        Assert.Equal(ConnectionPhase.Idle, ctx.Phase);
        Assert.Equal("Stopped", capturedStatusText);
        Assert.Equal("Stopped", ctx.StatusText);
        Assert.Equal(StatusKind.Disabled, ctx.StatusKind);
    }

    [Fact]
    public void DurableState_AnimationTrackedOnStartAndStop()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-001", "1.2.3.4", false);

        ctx.StartPing();

        // PingModule fires WorkingAnimationRequested → ConnectionContext sets IsAnimating
        Assert.True(ctx.IsAnimating);
        Assert.NotNull(ctx.AnimationPrefix);

        ctx.StopPing();

        // StopPing fires AnimationStopped (indirectly via StatusChanged path)
        // but the explicit SurfaceAnimationStopped is not called by StopPing —
        // only by SSH connect/disconnect paths. Verify StopPing at least clears ping state.
        Assert.False(ctx.IsPinging);
    }

    [Fact]
    public void GlobalEvents_FireRegardlessOfActiveSubscription()
    {
        using var ctx = CreateContext();

        // Subscribe ONLY to global events, NOT active-tab events
        var phaseTransitions = new List<ConnectionPhase>();
        ctx.PhaseTransitioned += (_, to) => phaseTransitions.Add(to);

        ctx.SelectTail("SN-001", "1.2.3.4", false);
        ctx.StartPing();

        Assert.Contains(ConnectionPhase.Pinging, phaseTransitions);

        ctx.StopPing();
        Assert.Contains(ConnectionPhase.Idle, phaseTransitions);
    }

    [Fact]
    public void RequestDisconnect_FromIdle_DoesNotCrash()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("SN-001", "1.2.3.4", false);

        ctx.RequestDisconnect();

        Assert.Equal(ConnectionPhase.Disconnected, ctx.Phase);
        Assert.False(ctx.IsSelectionLocked);
    }

    [Fact]
    public async Task RequestConnect_FailureStopsAnimationBeforeTerminalStatus()
    {
        using var ctx = CreateContext();
        ctx.ConfigureSshConnectForTest((ip, user, pass) =>
        {
            Assert.Equal("192.0.2.90", ip);
            Assert.Equal("ssh-user", user);
            Assert.Equal("ssh-password", pass);
            return Task.FromResult(new SshConnectResult(false, "authentication denied"));
        });
        ctx.SelectTail("SN-090", "192.0.2.90", false);
        var events = new List<string>();
        ctx.AnimationRequested += prefix => events.Add($"animation:started:{prefix}");
        ctx.AnimationStopped += () => events.Add("animation:stopped");
        ctx.StatusChanged += (text, kind) => events.Add($"status:{kind}:{text}");
        ctx.MessageRequested += (title, message, severity) =>
            events.Add($"message:{severity}:{title}:{message}");

        await ctx.RequestConnect("ssh-user", "ssh-password");

        var terminalStatus = "status:Error:SSH connection failed: authentication denied";
        var terminalStatusIndex = events.IndexOf(terminalStatus);
        var animationStartIndex = events.IndexOf("animation:started:Connecting");
        var firstAnimationStopIndex = events.IndexOf("animation:stopped");
        Assert.True(animationStartIndex >= 0);
        Assert.True(firstAnimationStopIndex > animationStartIndex);
        Assert.True(terminalStatusIndex > firstAnimationStopIndex);
        Assert.Contains(
            "message:Error:SSH Start Failed:SSH connection failed: authentication denied",
            events);
        Assert.False(ctx.IsAnimating);
        Assert.Equal(ConnectionPhase.Idle, ctx.Phase);
    }

    [Fact(Timeout = 10_000)]
    public async Task RegisterQuickLinksModule_SnapshotTracksBusyLifecycle()
    {
        using var ctx = CreateContext();
        using var quickLinks = new QuickLinksModule(null);
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new BusyAssistantManager(async () =>
        {
            launchEntered.TrySetResult();
            await releaseLaunch.Task;
        });
        quickLinks.InitializeAssistant(assistant);
        quickLinks.SetCredentials("qb-user", "qb-password", "", "");
        ctx.RegisterQuickLinksModule(quickLinks);
        AppState? published = null;
        ctx.StateChanged += state => published = state;

        Assert.False(ctx.CurrentState.QuickLinksBusy);

        var launch = quickLinks.LaunchQuickbaseAsync("aircraft", "N12345");
        try
        {
            await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(quickLinks.IsBusy);

            ctx.NotifyQuickLinksBusyChanged();

            Assert.True(ctx.CurrentState.QuickLinksBusy);
            Assert.True(Assert.IsType<AppState>(published).QuickLinksBusy);

            releaseLaunch.TrySetResult();
            await launch.WaitAsync(TimeSpan.FromSeconds(3));
            ctx.NotifyQuickLinksBusyChanged();

            Assert.False(quickLinks.IsBusy);
            Assert.False(ctx.CurrentState.QuickLinksBusy);
            Assert.False(Assert.IsType<AppState>(published).QuickLinksBusy);
        }
        finally
        {
            releaseLaunch.TrySetResult();
            try { await launch.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { /* preserve the primary assertion or timeout */ }
        }
    }

    [Fact]
    public void PrepareCcsFtpSession_NullBeforeLease()
    {
        using var ctx = CreateContext();
        // No SSH connection → no lease → should return null
        var result = ctx.PrepareCcsFtpSession("admin", "pass");
        Assert.Null(result);
    }

    [Fact]
    public void HostKeyPromptRequested_RelaysDecision()
    {
        using var ctx = CreateContext();
        var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
        var key = new SshHostKeyPresented("ssh-ed25519", "KEY", "fp", null);
        var request = new SshHostKeyPromptRequest(
            SshHostKeyPromptKind.Unknown,
            identity,
            key,
            Array.Empty<SshKnownHostEntry>());

        ctx.HostKeyPromptRequested += req =>
        {
            Assert.Equal("10.1.2.3", req.Identity.KnownHostName);
            return SshHostKeyPromptDecision.Accept;
        };

        Assert.Equal(SshHostKeyPromptDecision.Accept, ctx.PromptForHostKeyForTest(request));
    }


    [Fact]
    public void SelectTailWithManualOverride_SetsFlagAndPrimitives()
    {
        using var ctx = CreateContext();
        Assert.False(ctx.HasManualTailOverride);

        ctx.SelectTailWithManualOverride("OVERRIDE-TAIL", "10.0.0.99", isWindowsTail: false);
        Assert.True(ctx.HasManualTailOverride);
        Assert.Equal("OVERRIDE-TAIL", ctx.Tail);
        Assert.Equal("10.0.0.99", ctx.TargetIp);
        Assert.False(ctx.IsWindowsTail);
    }

    [Fact]
    public void SelectTail_ClearsTailOverride()
    {
        using var ctx = CreateContext();
        ctx.SelectTailWithManualOverride("OVERRIDE", "10.0.0.99", isWindowsTail: true);
        Assert.True(ctx.HasManualTailOverride);
        // Picking a fresh CSV row clears the override.
        ctx.SelectTail("REAL-TAIL", "10.0.0.1", isWindowsTail: true);
        Assert.False(ctx.HasManualTailOverride);
    }

    [Fact]
    public void ClearTail_ClearsBothOverrideFlags()
    {
        using var ctx = CreateContext();
        ctx.SelectTailWithManualOverride("OVERRIDE", "10.0.0.99", isWindowsTail: false);
        ctx.SelectTailWithManualIpOverride("OVERRIDE", "10.0.0.50", isWindowsTail: false);
        Assert.True(ctx.HasManualTailOverride);
        Assert.True(ctx.HasManualIpOverride);
        ctx.ClearTail();
        Assert.False(ctx.HasManualTailOverride);
        Assert.False(ctx.HasManualIpOverride);
    }

    private sealed class BusyAssistantManager(Func<Task> openQuickbase) : IAssistantManager
    {
        public bool QuickbaseButtonsEnabled => true;
        public bool AssetPandaButtonsEnabled => false;
        public bool HasQuickbaseCreds => true;
        public bool HasAssetCreds => false;

#pragma warning disable CS0067 // Required by IAssistantManager; this focused fake never changes session state.
        public event Action? SessionStateChanged;
#pragma warning restore CS0067

        public void UpdateCredentials(string qbUser, string qbPass, string apUser, string apPass) { }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task EnsureSessionsAsync() => Task.CompletedTask;
        public Task OpenQuickbaseAsync(string tableKey, string tail) => openQuickbase();
        public Task OpenAssetPandaAsync(string tail, bool assetItems = false) => Task.CompletedTask;
        public Task OpenFlightAwareAsync(string tail) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void SelectTailWithManualIpOverride_DoesNotClearTailOverride()
    {
        using var ctx = CreateContext();
        // First commit a tail override.
        ctx.SelectTailWithManualOverride("OVERRIDE", "10.0.0.99", isWindowsTail: false);
        Assert.True(ctx.HasManualTailOverride);
        // Now layer an IP override on top — tail override must survive.
        ctx.SelectTailWithManualIpOverride("OVERRIDE", "10.0.0.50", isWindowsTail: false);
        Assert.True(ctx.HasManualTailOverride);
        Assert.True(ctx.HasManualIpOverride);
    }

    [Fact]
    public void SelectTailWithManualOverride_DoesNotClearIpOverride()
    {
        using var ctx = CreateContext();
        // First commit an IP override.
        ctx.SelectTailWithManualIpOverride("REAL", "10.0.0.50", isWindowsTail: false);
        Assert.True(ctx.HasManualIpOverride);
        // Now layer a tail override — IP override must survive.
        ctx.SelectTailWithManualOverride("OVERRIDE", "10.0.0.50", isWindowsTail: false);
        Assert.True(ctx.HasManualIpOverride);
        Assert.True(ctx.HasManualTailOverride);
    }
}

internal sealed class ImmediateOfflinePingProbe : IPingProbe
{
    public List<(string Ip, int TimeoutMs)> SendCalls { get; } = [];

    public Task<PingProbeReply?> SendPingAsync(
        string ip,
        int timeoutMs,
        TimeSpan? hardTimeout = null)
    {
        SendCalls.Add((ip, timeoutMs));
        return Task.FromResult<PingProbeReply?>(null);
    }

    public Task<bool> CheckPingAsync(string ip) => Task.FromResult(false);
    public Task<bool> CheckSshPortAsync(
        string ip,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> CheckRdpPortAsync(
        string ip,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
}

internal sealed class ImmediateOnlinePingProbe : IPingProbe
{
    public Task<PingProbeReply?> SendPingAsync(
        string ip,
        int timeoutMs,
        TimeSpan? hardTimeout = null) =>
        Task.FromResult<PingProbeReply?>(
            new PingProbeReply(IPStatus.Success, RoundtripTime: 41));

    public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);
    public Task<bool> CheckSshPortAsync(
        string ip,
        CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<bool> CheckRdpPortAsync(
        string ip,
        CancellationToken cancellationToken = default) => Task.FromResult(true);
}

internal sealed class ImmediateProtocolPingProbe(
    bool sshReady,
    bool rdpReady) : IPingProbe
{
    public Task<PingProbeReply?> SendPingAsync(
        string ip,
        int timeoutMs,
        TimeSpan? hardTimeout = null) =>
        Task.FromResult<PingProbeReply?>(
            new PingProbeReply(IPStatus.Success, RoundtripTime: 45));

    public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);

    public Task<bool> CheckSshPortAsync(
        string ip,
        CancellationToken cancellationToken = default) => Task.FromResult(sshReady);

    public Task<bool> CheckRdpPortAsync(
        string ip,
        CancellationToken cancellationToken = default) => Task.FromResult(rdpReady);
}
