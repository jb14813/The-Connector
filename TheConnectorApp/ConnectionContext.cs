using System.Linq;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Modules.Ipc;
using TheConnectorApp.Services;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;

namespace TheConnectorApp;

/// <summary>
/// Owns all per-connection modules and their internal event wiring.
/// Form1 subscribes to surface events (active-tab + global tiers) and calls commands.
/// Phase 2 instantiates N of these — one per tab.
/// </summary>
internal sealed partial class ConnectionContext : IDisposable
{
    // ── Owned modules (creation order — dispose is reverse) ─────────

    private readonly ISshHostKeyVerifier _hostKeyVerifier;
    private readonly SshConnectionManager _sshManager;
    public ShellSessionOwner ShellSessions { get; }
    private readonly object _shellCompanionGate = new();
    private readonly HashSet<Task> _shellCompanionCleanup = [];
    private ShellCompanionHost? _shellCompanion;
    internal ShellCompanionHost ShellCompanion
    {
        get
        {
            lock (_shellCompanionGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _shellCompanion ??= new(this, ShellSessions, new TerminalCompanionLauncher());
            }
        }
    }

    internal void RevokeShellCompanion(ShellCompanionStopReason reason)
    {
        lock (_shellCompanionGate)
        {
            _shellCompanionCleanup.RemoveWhere(task => task.IsCompleted);
            foreach (var host in new[] { _shellCompanion, _ccsShellCompanion })
            {
                if (host is null) continue;
                host.Revoke(reason);
                _shellCompanionCleanup.Add(host.DisposeAsync().AsTask());
            }
            _shellCompanion = null;
            _ccsShellCompanion = null;
        }
    }
    private readonly AppCoordinator _coordinator;
    private readonly PingModule _pingModule;
    private readonly SshModule _sshModule;
    private readonly RemoteCommandService _remoteCmd;
    private readonly RemoteCommandModule _remoteCommandModule;
    private readonly RdpModule _rdpModule;
    private readonly Action<string, string> _persistRdpCredentials;
    private readonly FtpModule _ftpModule;
    private readonly IpcFtpHost _ipcFtpHost = new();
    private readonly VncService _vncService;
    private readonly LaunchModule _launchModule;

    // ── Stable tunnel infrastructure ────────────────────────────────

    private readonly PortManager _portManager;
    private TunnelEndpointLease? _lease;

    // ── Stored state ────────────────────────────────────────────────

    private string? _tail;
    private string? _targetIp;
    private bool _isWindowsTail;
    private string? _manualIpOverride;
    private string? _tabSlug;
    private ConnectionSettings? _settings;
    private AppState? _lastState;
    private bool _disposed;

    // Set true by SelectTailWithManualOverride. Cleared by SelectTail (a fresh
    // CSV-row pick) and ClearTail. Independent of _manualIpOverride —
    // SelectTailWithManualIpOverride must NOT clear this, and likewise
    // SelectTailWithManualOverride must NOT clear _manualIpOverride.
    private bool _hasManualTailOverride;

    // ── Active-tab surface events ───────────────────────────────────

    public event Action<AppState>? StateChanged;
    public event Action<string, StatusKind>? StatusChanged;
    public event Action<long?>? PingTimeChanged;
    public event Action<string>? AnimationRequested;
    public event Action? AnimationStopped;

    // ── Global surface events ───────────────────────────────────────

    public event Action<ConnectionPhase, ConnectionPhase>? PhaseTransitioned;
    public event Action<string, long>? PingReplyObserved;
    // Presentation only: actual retarget/disposal closes this context's old shell window.
    public event Action? ShellPresentationInvalidated;
    public event Action<string, string, MessageSeverity>? MessageRequested;
    public event Action<string, string, Action, Action>? ConfirmRequested;
    public event Func<SshHostKeyPromptRequest, SshHostKeyPromptDecision>? HostKeyPromptRequested;

    // ── Durable display state ───────────────────────────────────────

    public string StatusText { get; private set; } = string.Empty;
    public StatusKind StatusKind { get; private set; }
    public long? LastPingMs { get; private set; }
    public bool IsAnimating { get; private set; }
    public string? AnimationPrefix { get; private set; }

    // ── Queries ─────────────────────────────────────────────────────

    public AppState CurrentState => _lastState ?? _coordinator.CurrentState;
    public ConnectionPhase Phase => _coordinator.CurrentPhase;
    public string? Tail => _tail;
    public string? TargetIp => _targetIp;
    public bool HasManualIpOverride => !string.IsNullOrWhiteSpace(_manualIpOverride);
    public bool HasManualTailOverride => _hasManualTailOverride;
    /// <summary>Per-tab log slug (SHA1 of tail+ip). Null before SelectTail.</summary>
    public string? TabSlug => _tabSlug;
    public bool IsWindowsTail => _isWindowsTail;
    // 2026-09-11 (v8.0.1): set by Form1 whenever this tab's selection kind
    // changes. A copy station's VNC button connects straight to the station,
    // so Connect must start its VNC server on the network (OnSshModuleConnected).
    public bool IsCopyStation { get; set; }
    public bool IsPinging => _pingModule.IsPinging;
    public bool IsConnecting => _sshModule.IsConnecting || _rdpModule.IsConnecting;
    public CancellationToken LifetimeToken => _coordinator.LifetimeToken;

    public TunnelPorts? CurrentTunnelPorts { get; private set; }

    public bool IsSelectionLocked =>
        _pingModule.IsPinging ||
        _sshModule.IsConnecting ||
        _rdpModule.IsConnecting ||
        _sshModule.IsConnected ||
        _sshModule.IsActive ||
        // 2026-04-27: include auto-recovery so the dropdown / search / refresh
        // controls can't change tail or call SelectTail on a recovering
        // context. _sshActive flips false on health-loss before ConnectionLost
        // fires, so without this the recovery window was unprotected — only
        // _autoRecovering signals "still owned, don't touch."
        _sshModule.IsAutoRecovering;

    // ── Constructor ─────────────────────────────────────────────────

    public ConnectionContext(
        SynchronizationContext? syncContext,
        ProcessLauncherModule processLauncher,
        PortManager portManager,
        RdpModule? rdpModule = null,
        Action<string, string>? persistRdpCredentials = null,
        IPingProbe? pingProbe = null,
        IShellSessionSource? shellSource = null,
        ICcsShellSessionSource? ccsShellSource = null)
    {
        _portManager = portManager;

        // 1. SshConnectionManager (shared between SshModule + RemoteCommandService)
        _hostKeyVerifier = new SshHostKeyVerifier(new SshKnownHostsStore(), PromptForHostKey);
        _sshManager = new SshConnectionManager(_hostKeyVerifier);
        _mainShellSource = shellSource ?? _sshManager;
        ShellSessions = new ShellSessionOwner(_mainShellSource);
        _ccsShellSource = ccsShellSource ?? new CcsShellSessionSource(_hostKeyVerifier);
        CcsShellSessions = new ShellSessionOwner(_ccsShellSource);
        _mainShellSource.ShellTransportInvalidated += _ccsShellSource.Invalidate;
        _sshManager.RegisterMainHostKeyIdentityProvider(() =>
            SshHostKeyIdentity.ForEndpoint(_targetIp ?? string.Empty, 22, _tail));
        _sshManager.RegisterCcsHostKeyIdentityProvider(() =>
            SshHostKeyIdentity.ForCcsTunnel(
                "127.0.0.1",
                checked((int)(CurrentTunnelPorts?.CcsSftpPort ?? 22u)),
                _tabSlug,
                _tail));
        _ipcFtpHost.RegisterHostKeyVerifier(_hostKeyVerifier);

        // 2. AppCoordinator
        _coordinator = new AppCoordinator();

        // 3. PingModule (callbacks reference fields assigned below — safe because
        //    they only execute after construction, never during)
        _pingModule = pingProbe is null
            ? new PingModule(syncContext)
            : new PingModule(syncContext, pingProbe);

        // 4. SshModule
        _sshModule = new SshModule(_sshManager, syncContext, _coordinator.LifetimeToken);

        // 5. RemoteCommandModule + RemoteCommandService
        _remoteCmd = new RemoteCommandService(_sshManager);
        _remoteCommandModule = new RemoteCommandModule(_remoteCmd);

        // 6. RdpModule
        _rdpModule = rdpModule ?? new RdpModule(new RdpLauncher(), processLauncher);
        _persistRdpCredentials = persistRdpCredentials ?? RdpModule.PersistCredentials;

        // Now that SshModule + RdpModule exist, set PingModule cross-module callbacks
        _pingModule.SetConnectionCheck(() => _sshModule.IsConnected);
        _pingModule.SetConnectingCheck(() => _sshModule.IsConnecting || _rdpModule.IsConnecting);

        // 7. FtpModule
        _ftpModule = new FtpModule();
        _ftpModule.RegisterSshModule(_sshModule);
        _ftpModule.RegisterPortsSource(() => CurrentTunnelPorts);
        _ftpModule.RegisterSessionProvider((user, pass) => PrepareCcsFtpSession(user, pass));
        _ftpModule.RegisterIpcHostProvider(() => _ipcFtpHost);
        _ftpModule.RegisterDeviceNameProvider(() => _tail);

        // 8. LaunchModule + VncService
        _vncService = new VncService(_sshManager);
        _launchModule = new LaunchModule(_vncService, processLauncher, _hostKeyVerifier);

        // Wire the synchronous confirm delegate for VNC's single-instance launch warning.
        // These run on the UI thread — ConfirmRequested handler (Form1) shows a
        // blocking MessageBox and invokes the onYes/onNo callback before returning.
        bool SyncConfirm(string title, string msg)
        {
            bool result = false;
            ConfirmRequested?.Invoke(title, msg, () => result = true, () => { });
            return result;
        }
        _launchModule.ConfirmAction = SyncConfirm;

        // Subscribe ConnectionContext to SSH Connected BEFORE coordinator
        // so lease/transport/ports are ready before phase transition
        _sshModule.Connected += OnSshModuleConnected;

        // Register modules with coordinator (AppCoordinator subscribes to Connected here)
        _coordinator.RegisterPingModule(_pingModule);
        _coordinator.RegisterSshModule(_sshModule);
        _coordinator.RegisterRemoteCommandModule(_remoteCommandModule);
        _coordinator.RegisterLaunchModule(_launchModule);

        // Wire remaining internal events (SSH Connected already wired above)
        WireInternalEvents();

        // Initialize state
        _lastState = _coordinator.CurrentState;
    }

    internal SshHostKeyPromptDecision PromptForHostKeyForTest(SshHostKeyPromptRequest request) =>
        PromptForHostKey(request);


    internal void SetCurrentTunnelPortsForTest(TunnelPorts ports) => CurrentTunnelPorts = ports;

    internal void ConfigureSshConnectForTest(
        Func<string, string, string, Task<SshConnectResult>> connect) =>
        _sshModule.ConnectTransportAsyncForTest = connect;

    internal void ConfigureSshShellLaunchForTest(string? sshExePath, bool skipHostKeyPreflight)
    {
        _launchModule.SshExePathProviderForTest = () => sshExePath;
        _launchModule.SkipHostKeyPreflightForTest = skipHostKeyPreflight;
    }

    internal void ConfigureCcsHostKeyTrustProbeForTest(
        Func<
            string,
            int,
            string,
            string,
            SshHostKeyIdentity,
            TimeSpan,
            string,
            (bool Success, string Error, SshNetHostKeyGate? HostKeyGate)> probe)
    {
        _sshManager.EnsureHostKeyTrustedOnPortOnceForTest = probe;
    }

    private SshHostKeyPromptDecision PromptForHostKey(SshHostKeyPromptRequest request)
    {
        var handler = HostKeyPromptRequested;
        return handler is null ? SshHostKeyPromptDecision.Reject : handler.Invoke(request);
    }

    // ── Commands ────────────────────────────────────────────────────

    public void SelectTail(string tail, string ip, bool isWindowsTail)
    {
        // Fresh CSV-row pick — clear both override flags.
        _manualIpOverride = null;
        _hasManualTailOverride = false;
        SelectTailCore(tail, ip, isWindowsTail);
    }

    public void SelectTailWithManualIpOverride(string tail, string ip, bool isWindowsTail)
    {
        _manualIpOverride = ip;
        SelectTailCore(tail, ip, isWindowsTail);
    }

    public void SelectTailWithManualOverride(string tail, string ip, bool isWindowsTail)
    {
        // Tail/serial user-supplied. Preserve any active IP override — the two
        // override flags toggle independently. Form1 owns the synthesized
        // TailEntry; ConnectionContext just remembers the primitives plus the flag.
        _hasManualTailOverride = true;
        SelectTailCore(tail, ip, isWindowsTail);
    }

    private void SelectTailCore(string tail, string ip, bool isWindowsTail)
    {
        InvalidateShellSessions();
        _lease?.DetachTransport();
        CurrentTunnelPorts = null;
        var alg = _lease?.Endpoints.OfType<FtpAlgEndpoint>().FirstOrDefault();
        alg?.ClearSession();

        // Clean up RDP/VNC resources from the previous tail so the new tail
        // doesn't inherit stale credentials or temp drives.
        CleanupRdpResources();
        _launchModule.Reset();

        var previousTail = _tail;
        var previousIp = _targetIp;
        _tail = tail;
        // Validate IP to prevent injection through hostile CSV data.
        // IP flows into URLs, FTP args, RDP files, and SSH targets.
        string? validatedIp = ip;
        if (!string.IsNullOrWhiteSpace(ip) && !System.Net.IPAddress.TryParse(ip, out _))
        {
            AssistantLogger.Warn($"Invalid IP address '{ip}' for tail '{tail}' — rejected");
            validatedIp = null;
        }
        _targetIp = validatedIp;
        if (!string.Equals(previousTail, _tail, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previousIp, _targetIp, StringComparison.OrdinalIgnoreCase))
        {
            RevokeShellCompanion(ShellCompanionStopReason.ContextRemoved);
            ShellPresentationInvalidated?.Invoke();
        }
        _isWindowsTail = isWindowsTail;

        // Compute tab slug from (tail, ip) and push to networking subsystems
        // so every SSH / tunnel / VNC log record from this point forward is
        // tagged with the owning tab. Derived deterministically so a user who
        // closes + reopens the same aircraft gets the same slug across sessions.
        // Fully-qualified — the enclosing class now exposes a TabSlug property
        // that would otherwise shadow the Services.TabSlug type lookup.
        _tabSlug = Services.TabSlug.For(_tail, _targetIp);
        _sshManager.TabSlug = _tabSlug;
        _pingModule.TabSlug = _tabSlug;
        _lease?.SetTabSlug(_tabSlug);

        _pingModule.Reset();
        _coordinator.OnTailChanged(isWindowsTail, validatedIp);
        ClearDurableDisplayState();
    }

    public void ClearTail()
    {
        InvalidateShellSessions();
        RevokeShellCompanion(ShellCompanionStopReason.ContextRemoved);
        ShellPresentationInvalidated?.Invoke();
        _tail = null;
        _targetIp = null;
        _manualIpOverride = null;
        _hasManualTailOverride = false;   // 2026-05-08: clear tail override too
        _isWindowsTail = false;
        _tabSlug = null;
        _sshManager.TabSlug = null;
        _pingModule.TabSlug = null;
        _lease?.SetTabSlug(null);
        _pingModule.Reset();
        CleanupRdpResources();
        _coordinator.OnTailCleared();
        var algOnClear = _lease?.Endpoints
            .OfType<FtpAlgEndpoint>()
            .FirstOrDefault();
        algOnClear?.ClearSession();
        // Clear durable display state so blank tabs don't show stale values
        ClearDurableDisplayState();
    }

    private void ClearDurableDisplayState()
    {
        SurfaceStatusChanged(string.Empty, StatusKind.Info);
        SurfacePingTimeChanged(null);
        SurfaceAnimationStopped();
    }

    public void StartPing()
    {
        if (string.IsNullOrWhiteSpace(_targetIp)) return;
        _coordinator.TransitionTo(ConnectionPhase.Pinging);
        _ = _pingModule.Start(_targetIp, _isWindowsTail);
    }

    public void StopPing()
    {
        _pingModule.Stop();
        _coordinator.TransitionTo(ConnectionPhase.Idle);
        SurfaceStatusChanged("Stopped", StatusKind.Disabled);
    }

    public async Task RequestConnect(string user, string password)
    {
        if (string.IsNullOrWhiteSpace(_targetIp)) return;

        _pingModule.StopReadyMonitor();
        SurfaceAnimationRequested("Connecting");
        SurfaceStatusChanged("Connecting...", StatusKind.Info);

        try
        {
            await _coordinator.RequestSshConnectAsync(_targetIp, user, password);
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ssh, _tabSlug, "request.connect.fail",
                "RequestSshConnectAsync failed", ex.InnerException ?? ex);
        }

        // If connect failed, coordinator has already transitioned to Idle
        // and fired StatusRequested (which our handler surfaced as StatusChanged + MessageRequested).
        // We handle remaining cleanup here.
        if (_coordinator.CurrentPhase != ConnectionPhase.Connected)
        {
            _pingModule.Reset();
            _launchModule.Reset();
            SurfaceAnimationStopped();
            SurfacePingTimeChanged(null);
            // 2026-05-12 (v7.0.24): removed `SystemSounds.Exclamation.Play()`.
            // Every connect-failure path already shows a MessageBox whose icon
            // (Error or Warning) plays its own Windows sound — the explicit
            // Exclamation here stacked a redundant second sound on top. The
            // dialog's icon sound is the audible cue now.
        }
    }

    public void RequestDisconnect()
    {
        InvalidateShellSessions();
        _coordinator.RequestSshDisconnect();
    }

    private void CleanupRdpResources()
    {
        try
        {
            _rdpModule.CleanupTempDrives();
            _rdpModule.CleanupTermsrvCredentials();
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.App, _tabSlug, "rdp.cleanup.fail",
                "RDP resource cleanup failed", ex);
        }
    }

    public void LaunchVnc(
        string? vncPassword,
        // 2026-09-09 (v7.10.0): Copy tabs pass their own VNC username and name
        // the Copy-Stations page in the "password required" message.
        string? vncUsername = null,
        string credentialPageName = "Credentials")
    {
        var ports = CurrentTunnelPorts;
        if (ports is null) return;
        if (_launchModule.LaunchVnc(ports.VncPort, vncPassword, vncUsername, credentialPageName) == LaunchResult.Launched)
            SurfaceStatusChanged("VNC Launched", StatusKind.Success);
    }

    // 2026-09-10 (v7.11.1): a copy station that is not a Windows workstation
    // opens VNC straight to the station's VNC port (display :1), with no SSH
    // session or tunnel. Same credentials and messages as LaunchVnc.
    public void LaunchDirectVnc(string? vncPassword, string? vncUsername, string credentialPageName)
    {
        if (string.IsNullOrWhiteSpace(_targetIp)) return;
        if (_launchModule.LaunchVnc(_targetIp, (uint)NetworkConstants.VncPort, vncPassword, vncUsername, credentialPageName) == LaunchResult.Launched)
            SurfaceStatusChanged("VNC Launched", StatusKind.Success);
    }

    public void LaunchSfcs()
    {
        var ports = CurrentTunnelPorts;
        if (ports is null) return;
        // v6.6.0: launch by per-tab loopback alias host instead of a port on
        // 127.0.0.1. SfcsHost is the tab's 127.64.x.y address bound to the
        // fixed :80 (entry) and :8080 (content) ports — opening the URL
        // http://{SfcsHost}/ lets the SFCS frontend's hard-coded :8080
        // follow-up traffic land on the same alias automatically because
        // the browser derives the content origin from the page origin.
        _launchModule.LaunchSfcs(ports.SfcsHost);
    }

    public void LaunchRdp(
        string user, string password,
        int width, int height,
        bool smartSizing, bool clipboardEnabled,
        bool autoReconnect, bool mapAllDrives,
        IReadOnlyList<string> extraFolders,
        // 2026-09-09 (v7.10.0): the Copy companion passes promptForCredentials
        // when it has no complete login, and ALWAYS passes persistCredentials:
        // false so a copy-station connection can never overwrite the aircraft
        // RDP credential (spec section 7.2).
        bool promptForCredentials = false,
        bool persistCredentials = true)
    {
        if (string.IsNullOrWhiteSpace(_targetIp)) return;
        if (persistCredentials)
        {
            _persistRdpCredentials(user, password);
        }

        var result = _rdpModule.Launch(_targetIp, user, password, width, height,
            smartSizing, clipboardEnabled, autoReconnect, mapAllDrives, extraFolders,
            promptForCredentials);

        if (result == LaunchResult.Launched && !_sshModule.IsConnected)
            _pingModule.StartReadyMonitor();
    }

    public async Task LaunchFtp(string user, string password)
    {
        if (string.IsNullOrWhiteSpace(_targetIp) || string.IsNullOrWhiteSpace(_tail)) return;
        if (!_sshModule.IsConnected)
        {
            MessageRequested?.Invoke(
                "Connection Required",
                "Start a connection first (Ping -> Connect) before opening FTP.",
                MessageSeverity.Info);
            return;
        }

        await _ftpModule.LaunchMainFtpAsync(
            _targetIp, user, password,
            _settings?.FtpLocalPath,
            _settings?.FtpEnsureTailFolder ?? false,
            _settings?.FtpCreateDailyFolders ?? false,
            _tail);
    }

    public async Task LaunchCcsFtp(string ccsUser, string ccsPass)
    {
        await _ftpModule.LaunchCcsFtpAsync(
            ccsUser, ccsPass,
            _settings?.CcsFtpLocalPath);
    }

    public async Task RunMainCommand(RemoteCommandKind kind, string password, string command,
        string failMessage, string failTitle)
    {
        bool isPowerAction = kind is RemoteCommandKind.Restart or RemoteCommandKind.Shutdown;
        if (isPowerAction)
            _coordinator.ArmExpectedPowerAction(kind);

        bool accepted = await _remoteCommandModule.RunMainCommandAsync(
            kind, password, command, failMessage, failTitle);
        if (isPowerAction && !accepted)
            _coordinator.CancelExpectedPowerAction(kind);
    }

    public async Task RunCcsCommand(string ccsUser, string ccsPass, string command,
        string failMessage, string failTitle, bool useSudo)
    {
        var ports = CurrentTunnelPorts;
        if (ports is null) return;
        await _remoteCommandModule.RunCcsCommandAsync(ccsUser, ccsPass, command, failMessage, failTitle, ports.CcsSftpPort, useSudo);
    }

    public void LaunchLogs()
    {
        if (string.IsNullOrWhiteSpace(_tail)) return;
        // Fire-and-forget: filesystem probing runs off the UI thread inside OpenLogsFolderAsync.
        _ = _launchModule.OpenLogsFolderAsync(_tail, _isWindowsTail, _settings?.FtpLocalPath)
            .ContinueWith(t => NetLog.Error(NetLogCategory.App, _tabSlug, "logs.open.fail",
                "Open logs folder failed", t.Exception?.InnerException),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    public void LaunchRouter()
    {
        if (string.IsNullOrWhiteSpace(_targetIp)) return;
        _launchModule.LaunchRouter(_targetIp);
    }

    private SshHostKeyIdentity BuildCcsSftpHostKeyIdentity(TunnelPorts ports) =>
        SshHostKeyIdentity.ForCcsTunnel(
            "127.0.0.1",
            checked((int)ports.CcsSftpPort),
            _tabSlug,
            _tail);

    /// <summary>
    /// Provisions session credentials for the CCS FTP ALG endpoint.
    /// Returns null if no FTP ALG endpoint exists in the lease.
    /// </summary>
    public (string SessionUser, string SessionPass)? PrepareCcsFtpSession(string ccsUser, string ccsPass)
    {
        var algEndpoint = _lease?.Endpoints
            .OfType<FtpAlgEndpoint>()
            .FirstOrDefault();
        if (algEndpoint is null) return null;
        return algEndpoint.PrepareSession(ccsUser, ccsPass);
    }

    public void UpdateSettings(ConnectionSettings settings)
    {
        _settings = settings;
    }

    public void UpdateSshCredentials(string username, string password)
    {
        _sshModule.UpdateSavedCredentials(username, password);
    }

    public void RegisterQuickLinksModule(QuickLinksModule module)
    {
        _coordinator.RegisterQuickLinksModule(module);
    }

    public void NotifyQuickLinksBusyChanged()
    {
        _coordinator.PublishSnapshot();
    }

    // ── Internal event wiring ───────────────────────────────────────

    private void WireInternalEvents()
    {
        // 5.1 Ping → State transitions
        _pingModule.PingSucceeded += OnPingSucceeded;
        _pingModule.PingFailed += OnPingFailed;
        _pingModule.ReadyLost += OnReadyLost;
        // Ping-reply without a confirmed port is a state transition that
        // affects button visibility (router enables on "Online!") — publish
        // a coordinator snapshot so Form1.UpdateSessionButtons refreshes.
        _pingModule.OnlineButNotReadyEntered += OnOnlineButNotReadyEntered;

        // 5.2 SSH → Module coordination (Connected wired in constructor for ordering)
        _coordinator.SshConnected += OnCoordinatorSshConnected;
        _coordinator.SshDisconnected += OnCoordinatorSshDisconnected;
        _coordinator.RecoveryStarted += OnRecoveryStarted;

        // 5.4 Command lifecycle
        _remoteCommandModule.CommandStarted += OnCommandStarted;
        _remoteCommandModule.CommandCompleted += OnCommandCompleted;
        _launchModule.VncReadyChanged += OnVncReadyChanged;

        // 5.5 Surfaced events
        _pingModule.StatusChanged += OnPingStatusChanged;
        _pingModule.PingTimeChanged += OnPingTimeChangedInternal;
        _pingModule.PingReplyObserved += OnPingReplyObserved;
        _pingModule.WorkingAnimationRequested += OnWorkingAnimationRequested;
        _pingModule.WorkingAnimationStopped += OnWorkingAnimationStopped;
        _coordinator.PhaseTransitioned += OnPhaseTransitioned;
        _coordinator.StatusRequested += OnCoordinatorStatusRequested;
        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _remoteCommandModule.MessageRequested += OnModuleMessageRequested;
        _launchModule.MessageRequested += OnModuleMessageRequested;
        _ftpModule.MessageRequested += OnFtpModuleMessageRequested;
        _launchModule.ConfirmCreateFolder += OnConfirmCreateFolder;
        _rdpModule.LaunchCompleted += OnRdpLaunchCompleted;
        _ftpModule.LaunchCompleted += OnFtpLaunchCompleted;
    }

    // ── Internal event handlers ─────────────────────────────────────

    // 5.1 Ping
    private void OnPingSucceeded()
    {
        if (_isWindowsTail != _pingModule.IsWindowsTail)
        {
            _isWindowsTail = _pingModule.IsWindowsTail;
            _coordinator.UpdateEffectiveTailType(_isWindowsTail);
        }
        _coordinator.TransitionTo(ConnectionPhase.Ready);
        _pingModule.StartReadyMonitor();
        SurfaceStatusChanged(_isWindowsTail ? "RDP Ready" : "SSH Ready", StatusKind.Success);
    }

    private void OnPingFailed(string msg)
    {
        _coordinator.TransitionTo(ConnectionPhase.Idle);
        SurfaceStatusChanged(msg, StatusKind.Error);
    }

    private void OnReadyLost(bool onlineButNotReady)
    {
        _coordinator.TransitionTo(ConnectionPhase.Pinging);
        _ = _pingModule.RestartPingSweep(onlineButNotReady);
    }

    private void OnOnlineButNotReadyEntered()
    {
        // BuildSnapshot already reads _pingModule.OnlineButNotReady live.
        // A bare PublishSnapshot is enough to propagate PingModule's
        // already-true OnlineButNotReady into Form1.UpdateSessionButtons.
        // Same signal for SSH and RDP aircraft — PingModule fires the
        // event above its isWindowsTail branch so both surface the router
        // button identically.
        _coordinator.PublishSnapshot();
    }

    // 5.2 SSH coordination
    private void OnSshModuleConnected()
    {
        ShellSessions.NotifyTransportAvailable();
        if (_lease is null)
            // v6.6.0: pass the tab slug into the allocator so PortManager's
            // sticky-by-slug SFCS alias preference applies — a same-tab
            // reconnect prefers its prior 127.64.x.y, keeping any open
            // SFCS browser windows pointed at the still-valid origin.
            // Null is fine: ConnectionContext can lease before tail/slug is
            // resolved (startup path), and the allocator handles the null
            // case by skipping the preference lookup.
            _lease = _portManager.CreateLease(_tabSlug);
        // Lease was created before tail was bound (app startup path) or is
        // being reused across tail changes — tag it now so per-channel log
        // records get the current tab slug.
        _lease.SetTabSlug(_tabSlug);
        _lease.AttachTransport(_sshManager);
        CurrentTunnelPorts = _lease.StablePorts;

        // Wake any CCS supervisor parked on _transportAttached.WaitAsync so it can
        // run the next reconnect attempt against the freshly attached tunnel. Main
        // supervisors don't observe this signal (their IsCcs filter early-returns).
        // Fan-out is synchronous; per-session exceptions are logged inside the host.
        _ipcFtpHost.NotifyTransportAttached();

        _pingModule.StartReadyMonitor();
        if (_sshModule.SessionToken != CancellationToken.None && CurrentTunnelPorts != null)
        {
            // v8.0.1: a copy station starts its VNC server on the network (IsCopyStation).
            _ = _launchModule.WarmUpVncAsync(_sshModule.SessionToken, CurrentTunnelPorts.VncPort, IsCopyStation)
                .ContinueWith(t => NetLog.Error(NetLogCategory.Vnc, _tabSlug, "warmup.exception",
                    "VNC warmup failed", t.Exception?.InnerException),
                    TaskContinuationOptions.OnlyOnFaulted);
        }

        _ = _sshModule.RefreshCcsAvailabilityAsync(CurrentTunnelPorts!)
            .ContinueWith(t => NetLog.Error(NetLogCategory.Ccs, _tabSlug, "refresh.exception",
                "CCS availability refresh failed", t.Exception?.InnerException),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private void OnCoordinatorSshConnected()
    {
        SurfaceAnimationStopped();
        SurfaceStatusChanged("Connected!", StatusKind.Success);
    }

    private void OnCoordinatorSshDisconnected()
    {
        InvalidateShellSessions();
        _lease?.DetachTransport();
        CurrentTunnelPorts = null;
        _pingModule.Reset();
        _launchModule.Reset();

        // Explicit user disconnect path — Disconnect button / tail switch / tab close /
        // app shutdown. Per spec G8 (user intent wins), every live FZConnector session
        // goes away; CCS and Main alike. Recovery-driven SSH drops route through
        // OnRecoveryStarted (which signals via NotifyTransportDetached, NOT this handler).
        // Fire-and-forget — the host is self-marshaling and disposal is cheap.
        _ = _ipcFtpHost.CloseSessionAsync().AsTask().ContinueWith(
            t => NetLog.Error(NetLogCategory.Ipc, _tabSlug, "session.close.fail.disconnect",
                "IPC session close on disconnect failed", t.Exception?.InnerException),
            TaskContinuationOptions.OnlyOnFaulted);

        SurfaceAnimationStopped();
        SurfaceStatusChanged("Disconnected.", StatusKind.Disabled);
        SurfacePingTimeChanged(null);
    }

    private void OnRecoveryStarted()
    {
        InvalidateShellSessions();
        _lease?.DetachTransport();
        _pingModule.StopReadyMonitor();
        _pingModule.ClearReadyState();
        _launchModule.Reset();

        // v6.5.0 behavioral change. Pre-v6.5.0 this handler called
        // _ipcFtpHost.CloseSessionAsync() which disposed every live FZConnector
        // session — the user lost all FZ windows the instant SSH dropped, even on
        // a sub-second tunnel hiccup. The supervisor pattern (Task 5-7) lets us
        // signal the transport-down state instead of tearing down: CCS session
        // supervisors cancel their current worker and park on _transportAttached,
        // re-running the OpenSessionFrame swap once OnSshModuleConnected fires
        // NotifyTransportAttached. Main sessions ignore the signal because their
        // ITransferClient connects to <tail>:22 directly — independent of the
        // tunnel — and reconnects on its own.
        _ipcFtpHost.NotifyTransportDetached();

        SurfacePingTimeChanged(null);
    }

    // 5.4 Command lifecycle
    private void OnCommandStarted() => _coordinator.PublishSnapshot();
    private void OnCommandCompleted() => _coordinator.PublishSnapshot();
    private void OnVncReadyChanged(bool ready) => _coordinator.PublishSnapshot();

    // 5.5 Surfaced events
    private void OnPingStatusChanged(string text, StatusKind kind) => SurfaceStatusChanged(text, kind);
    private void OnPingTimeChangedInternal(long? ms) => SurfacePingTimeChanged(ms);
    private void OnPingReplyObserved(string ip, long latencyMs) => PingReplyObserved?.Invoke(ip, latencyMs);
    private void OnWorkingAnimationRequested(string prefix) => SurfaceAnimationRequested(prefix);
    private void OnWorkingAnimationStopped() => SurfaceAnimationStopped();

    private void OnPhaseTransitioned(ConnectionPhase from, ConnectionPhase to)
    {
        PhaseTransitioned?.Invoke(from, to);
    }

    private void OnCoordinatorStatusRequested(string text, StatusKind kind)
    {
        // 2026-05-12 (v7.0.20): stop the Form1 working animation before
        // setting a terminal status. The animation timer runs at 300ms and
        // directly overwrites statusLabel.Text from Form1.Ping.cs:33 — if it
        // ticks between this status update and the post-await
        // SurfaceAnimationStopped() in RequestConnect, the user's status
        // gets clobbered back to "Connecting ..." after dismissing the SSH
        // failure dialog. Established pattern elsewhere (lines 683-684,
        // 704-705) is "stop animation, then set terminal status" — this
        // brings the coordinator-driven status path in line.
        // Info is the only kind that doesn't represent a terminal state
        // here (progress updates), so the animation stays running for it.
        if (kind != StatusKind.Info)
        {
            SurfaceAnimationStopped();
        }
        SurfaceStatusChanged(text, kind);
        // SSH failure special case: also show message dialog (absorbs Form1.cs:272-274)
        if (kind == StatusKind.Error && text.StartsWith("SSH connection failed"))
        {
            MessageRequested?.Invoke("SSH Start Failed", text, MessageSeverity.Error);
        }
    }

    private void OnCoordinatorStateChanged(AppState state)
    {
        _lastState = state;
        StateChanged?.Invoke(state);
    }

    private void OnModuleMessageRequested(string msg, string title, bool isError)
    {
        var severity = isError ? MessageSeverity.Error : MessageSeverity.Info;
        MessageRequested?.Invoke(title, msg, severity);
    }

    private void OnFtpModuleMessageRequested(string msg, string title, bool isError)
    {
        var severity = isError ? MessageSeverity.Error
                     : title.Contains("Missing") ? MessageSeverity.Warning
                     : MessageSeverity.Info;
        MessageRequested?.Invoke(title, msg, severity);
    }

    private void OnConfirmCreateFolder(string msg, string title, Action onYes, Action onNo)
    {
        ConfirmRequested?.Invoke(title, msg, onYes, onNo);
    }

    private void OnRdpLaunchCompleted(string? launchError, string? driveWarning)
    {
        if (launchError != null)
            MessageRequested?.Invoke("RDP Launch Failed", launchError, MessageSeverity.Error);
        else
            SurfaceStatusChanged("RDP Launched", StatusKind.Success);
        if (driveWarning != null)
            MessageRequested?.Invoke("RDP Drive Mapping", driveWarning, MessageSeverity.Warning);
        _coordinator.PublishSnapshot();
    }

    private void OnFtpLaunchCompleted(bool success, string? error)
    {
        if (!success && error is not null)
            NetLog.Error(NetLogCategory.Ftp, _tabSlug, "launch.fail",
                $"FTP launch failed: {error}");
        _coordinator.PublishSnapshot();
    }

    // ── Surface event helpers (update durable state + fire event) ───

    private void SurfaceStatusChanged(string text, StatusKind kind)
    {
        StatusText = text;
        StatusKind = kind;
        StatusChanged?.Invoke(text, kind);
    }

    private void SurfacePingTimeChanged(long? ms)
    {
        LastPingMs = ms;
        PingTimeChanged?.Invoke(ms);
    }

    private void SurfaceAnimationRequested(string prefix)
    {
        IsAnimating = true;
        AnimationPrefix = prefix;
        AnimationRequested?.Invoke(prefix);
    }

    private void SurfaceAnimationStopped()
    {
        IsAnimating = false;
        AnimationPrefix = null;
        AnimationStopped?.Invoke();
    }

    // ── Dispose ─────────────────────────────────────────────────────

    public void Dispose()
    {
        lock (_shellCompanionGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        RevokeShellCompanion(ShellCompanionStopReason.ContextRemoved);
        Task companionCleanup;
        lock (_shellCompanionGate) companionCleanup = Task.WhenAll(_shellCompanionCleanup);
        ShellPresentationInvalidated?.Invoke();
        ShellPresentationInvalidated = null;

        // 1. Unsubscribe all internal events (prevents raise-after-dispose)
        var shellCleanup = ShellSessions.DisposeAsync().AsTask();
        _mainShellSource.ShellTransportInvalidated -= _ccsShellSource.Invalidate;
        var ccsShellCleanup = Task.WhenAll(CcsShellSessions.DisposeAsync().AsTask(), _ccsShellSource.DisposeAsync().AsTask());
        UnwireInternalEvents();

        // 1b. Clear session credentials on FTP ALG endpoint before disposing lease
        var algDispose = _lease?.Endpoints
            .OfType<FtpAlgEndpoint>()
            .FirstOrDefault();
        algDispose?.ClearSession();

        // 1c. Dispose lease (stops endpoint listeners, returns ports to PortManager)
        _lease?.Dispose();

        // 1d. LaunchModule cleanup (temp VNC file)
        _launchModule.Reset();

        // 2. RdpModule cleanup (SUBST drives + TERMSRV credentials)
        _rdpModule.CleanupTempDrives();
        _rdpModule.CleanupTermsrvCredentials();

        // 2b. IPC FTP host (closes pipe, kills FZConnector child).
        // Run synchronously so the FZ process is gone before we Dispose() the
        // SshConnectionManager underneath it.
        try { _ipcFtpHost.DisposeAsync().AsTask().Wait(2000); }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ipc, _tabSlug, "host.dispose.fail",
                "IPC FTP host dispose failed", ex);
        }

        // 3. SshModule (stops health timer, cancels session CTS, resets CCS probe)
        _sshModule.Dispose();
        // Disconnect can unblock a ShellStream constructor. Never put this behind
        // waiting for that constructor's completion (SSH.NET cannot cancel it).
        var transportDisconnect = _sshManager.DisconnectInBackgroundAsync();

        // 4. PingModule (stops ping/ready timers)
        _pingModule.Dispose();

        // 5. AppCoordinator (cancels lifetime CTS)
        _coordinator.Shutdown();
        _coordinator.Dispose();

        // 6. Retain the manager through real owned-channel cleanup, off the UI.
        var channelCleanup = Task.WhenAll(shellCleanup, ccsShellCleanup, companionCleanup, transportDisconnect);
        if (channelCleanup.IsCompleted) _sshManager.Dispose();
        else _ = DisposeSshAfterChannelsAsync(channelCleanup);
    }

    private async Task DisposeSshAfterChannelsAsync(Task channelCleanup)
    {
        try { await channelCleanup.ConfigureAwait(false); }
        finally { _sshManager.Dispose(); }
    }

    private void UnwireInternalEvents()
    {
        _pingModule.PingSucceeded -= OnPingSucceeded;
        _pingModule.PingFailed -= OnPingFailed;
        _pingModule.ReadyLost -= OnReadyLost;
        _pingModule.OnlineButNotReadyEntered -= OnOnlineButNotReadyEntered;
        _sshModule.Connected -= OnSshModuleConnected;
        _coordinator.SshConnected -= OnCoordinatorSshConnected;
        _coordinator.SshDisconnected -= OnCoordinatorSshDisconnected;
        _coordinator.RecoveryStarted -= OnRecoveryStarted;
        _remoteCommandModule.CommandStarted -= OnCommandStarted;
        _remoteCommandModule.CommandCompleted -= OnCommandCompleted;
        _launchModule.VncReadyChanged -= OnVncReadyChanged;
        _pingModule.StatusChanged -= OnPingStatusChanged;
        _pingModule.PingTimeChanged -= OnPingTimeChangedInternal;
        _pingModule.PingReplyObserved -= OnPingReplyObserved;
        _pingModule.WorkingAnimationRequested -= OnWorkingAnimationRequested;
        _pingModule.WorkingAnimationStopped -= OnWorkingAnimationStopped;
        _coordinator.PhaseTransitioned -= OnPhaseTransitioned;
        _coordinator.StatusRequested -= OnCoordinatorStatusRequested;
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        _remoteCommandModule.MessageRequested -= OnModuleMessageRequested;
        _launchModule.MessageRequested -= OnModuleMessageRequested;
        _ftpModule.MessageRequested -= OnFtpModuleMessageRequested;
        _launchModule.ConfirmCreateFolder -= OnConfirmCreateFolder;
        _rdpModule.LaunchCompleted -= OnRdpLaunchCompleted;
        _ftpModule.LaunchCompleted -= OnFtpLaunchCompleted;
    }
}
