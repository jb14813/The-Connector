using TheConnectorApp.Modules;
using TheConnectorApp.Services;

namespace TheConnectorApp;

/// <summary>
/// Read-only snapshot of application state. Form1 derives button enable/disable states from this
/// via UpdateSessionButtons(). Phase-specific UI (status text, label color, action state) is driven
/// by targeted coordinator events (SshConnected, SshDisconnected, RecoveryStarted).
/// </summary>
internal sealed record AppState(
    ConnectionPhase Phase,
    bool IsWindowsTail,
    bool HasTailSelected,
    bool OnlineButNotReady,
    bool SshConnected,
    bool CcsSftpAvailable,
    bool CcsFtpAvailable,
    bool VncReady,
    RemoteCommandKind? RunningRemoteCommand,
    bool QuickLinksBusy
);

/// <summary>
/// Central coordinator owning the connection state machine.
/// Routes transitions between modules and publishes AppState snapshots.
/// </summary>
internal sealed class AppCoordinator : IDisposable
{
    private readonly CancellationTokenSource _lifetimeCts = new();
    private ConnectionPhase _phase = ConnectionPhase.Idle;
    private bool _hasTailSelected;
    private bool _isWindowsTail;
    private string? _currentTargetIp;
    private SshModule? _sshModule;
    private PingModule? _pingModule;
    private LaunchModule? _launchModule;
    private RemoteCommandModule? _remoteCommandModule;

    private QuickLinksModule? _quickLinksModule;
    private bool _shuttingDown;
    private readonly TimeProvider _clock;
    private RemoteCommandKind? _expectedPowerAction;
    private DateTimeOffset _expectedPowerActionExpiresAt;
    private static readonly TimeSpan ExpectedPowerActionWindow = TimeSpan.FromSeconds(30);

    public AppCoordinator(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    // ── Events ──────────────────────────────────────────────────────

    /// <summary>Raised after each state transition with a fresh AppState snapshot.</summary>
    public event Action<AppState>? StateChanged;

    /// <summary>Raised when the phase changes. Infrastructure modules (sound) subscribe.</summary>
    public event Action<ConnectionPhase, ConnectionPhase>? PhaseTransitioned;

    /// <summary>Targeted transition events — Form1 subscribes for phase-specific UI updates.
    /// These are real transition events only (not a mirror of every internal state change).</summary>
    public event Action? SshConnected;
    public event Action? SshDisconnected;
    public event Action? RecoveryStarted;
    public event Action<string, StatusKind>? StatusRequested;

    /// <summary>
    /// Emitted while the SshModule's indefinite recovery loop is active. Fires
    /// once immediately on entry, then every 30 s. Carries elapsed time since
    /// loop entry as a raw TimeSpan — consumers (e.g. a future "Reconnecting
    /// for 2 min" tooltip) format their own UI string from it. Deliberately
    /// NOT pre-formatted into a status string here: pre-formatting would
    /// resurrect the attempt-counter status semantics that v6.5.0 removed.
    /// </summary>
    public event Action<TimeSpan>? SessionHeartbeat;

    // ── Properties ──────────────────────────────────────────────────

    public ConnectionPhase CurrentPhase => _phase;
    public CancellationToken LifetimeToken => _lifetimeCts.Token;

    /// <summary>Returns a snapshot of the current state (for synchronous reads by UpdateSessionButtons).</summary>
    public AppState CurrentState => BuildSnapshot();

    // ── State Machine ───────────────────────────────────────────────

    /// <summary>
    /// Transition to a new phase. Publishes snapshot and phase transition event.
    /// No-op if already in the target phase.
    /// </summary>
    public void TransitionTo(ConnectionPhase newPhase)
    {
        var oldPhase = _phase;
        if (oldPhase == newPhase) return;

        if (!IsValidTransition(oldPhase, newPhase))
            AssistantLogger.Error($"Unexpected state transition: {oldPhase} → {newPhase}");

        _phase = newPhase;
        if (!_shuttingDown)
            PhaseTransitioned?.Invoke(oldPhase, newPhase);
        PublishSnapshot();
    }

    internal static bool IsValidTransition(ConnectionPhase from, ConnectionPhase to) => (from, to) switch
    {
        (ConnectionPhase.Idle, ConnectionPhase.Pinging) => true,
        (ConnectionPhase.Idle, ConnectionPhase.Connecting) => true,    // RDP direct connect
        (ConnectionPhase.Pinging, ConnectionPhase.Ready) => true,
        (ConnectionPhase.Pinging, ConnectionPhase.Idle) => true,       // ping stopped/failed
        (ConnectionPhase.Ready, ConnectionPhase.Connecting) => true,
        (ConnectionPhase.Ready, ConnectionPhase.Idle) => true,         // tail changed
        (ConnectionPhase.Ready, ConnectionPhase.Pinging) => true,      // ready lost
        // Retained as a defensive compatibility edge if RequestSshDisconnect is
        // invoked reentrantly while the coordinator is Ready. RDP launch no
        // longer exposes a Disconnect action or relies on this transition.
        (ConnectionPhase.Ready, ConnectionPhase.Disconnected) => true,
        (ConnectionPhase.Connecting, ConnectionPhase.Connected) => true,
        (ConnectionPhase.Connecting, ConnectionPhase.Idle) => true,    // connect failed
        (ConnectionPhase.Connected, ConnectionPhase.Disconnected) => true,
        (ConnectionPhase.Connected, ConnectionPhase.Recovering) => true,
        (ConnectionPhase.Disconnected, ConnectionPhase.Idle) => true,
        (ConnectionPhase.Disconnected, ConnectionPhase.Pinging) => true,
        (ConnectionPhase.Recovering, ConnectionPhase.Connected) => true,
        (ConnectionPhase.Recovering, ConnectionPhase.Disconnected) => true, // user cancelled recovery
        (ConnectionPhase.Recovering, ConnectionPhase.Idle) => true,         // recovery gave up
        (_, ConnectionPhase.Idle) => true,                                  // reset from any state
        _ => false,
    };

    // ── Coordinator API (called by Form1 / modules) ─────────────────

    public void OnTailChanged(bool isWindowsTail, string? targetIp)
    {
        ClearExpectedPowerAction();
        _hasTailSelected = true;
        _isWindowsTail = isWindowsTail;
        _currentTargetIp = targetIp;
        _sshModule?.Reset();
        _launchModule?.Reset();
        if (_phase != ConnectionPhase.Idle)
        {
            TransitionTo(ConnectionPhase.Idle);
        }
        else
        {
            PublishSnapshot();
        }
    }

    public void OnTailCleared()
    {
        ClearExpectedPowerAction();
        _hasTailSelected = false;
        _isWindowsTail = false;
        _currentTargetIp = null;
        _sshModule?.Reset();
        _launchModule?.Reset();
        if (_phase != ConnectionPhase.Idle)
        {
            TransitionTo(ConnectionPhase.Idle);
        }
        else
        {
            PublishSnapshot();
        }
    }

    public void UpdateEffectiveTailType(bool isWindowsTail)
    {
        _isWindowsTail = isWindowsTail;
        PublishSnapshot();
    }

    // ── Module Registration ────────────────────────────────────────

    public void RegisterPingModule(PingModule module) { _pingModule = module; }
    public void RegisterLaunchModule(LaunchModule module) { _launchModule = module; }
    public void RegisterRemoteCommandModule(RemoteCommandModule module) { _remoteCommandModule = module; }

    public void RegisterQuickLinksModule(QuickLinksModule module)
    {
        _quickLinksModule = module;
    }

    public void RegisterSshModule(SshModule module)
    {
        _sshModule = module;
        _sshModule.Connected += OnSshModuleConnected;
        _sshModule.ConnectionFailed += OnSshModuleConnectionFailed;
        _sshModule.ConnectionLost += OnSshModuleConnectionLost;
        _sshModule.CcsAvailabilityChanged += OnCcsAvailabilityChanged;
        _sshModule.RecoveryEnded += OnSshRecoveryEnded;
        _sshModule.RecoveryHeartbeat += OnSshRecoveryHeartbeat;
    }

    public async Task RequestSshConnectAsync(string ip, string username, string password)
    {
        _currentTargetIp = ip;
        TransitionTo(ConnectionPhase.Connecting);
        await _sshModule!.ConnectAsync(ip, username, password);
    }

    public void RequestSshDisconnect()
    {
        ClearExpectedPowerAction();
        _sshModule?.Disconnect();
        _launchModule?.Reset();
        TransitionTo(ConnectionPhase.Disconnected);
        SshDisconnected?.Invoke();
    }

    private void OnSshModuleConnected()
    {
        TransitionTo(ConnectionPhase.Connected);
        SshConnected?.Invoke();
    }

    private void OnSshModuleConnectionFailed(string error)
    {
        TransitionTo(ConnectionPhase.Idle);
        StatusRequested?.Invoke($"SSH connection failed: {error}", StatusKind.Error);
    }

    private void OnSshModuleConnectionLost()
    {
        var expectedAction = TakeExpectedPowerAction();
        if (expectedAction == RemoteCommandKind.Shutdown)
        {
            RequestSshDisconnect();
            return;
        }

        bool restarting = expectedAction == RemoteCommandKind.Restart;
        TransitionTo(ConnectionPhase.Recovering);
        StatusRequested?.Invoke(
            restarting ? "Restarting" : "Connection lost - retrying",
            StatusKind.Error);

        if (_currentTargetIp is not null && _sshModule is not null)
        {
            _sshModule.StartAutoRecovery(_currentTargetIp);
        }
        RecoveryStarted?.Invoke();
    }

    private void OnCcsAvailabilityChanged(bool _, bool __) => PublishSnapshot();

    private void OnSshRecoveryEnded()
    {
        if (_phase == ConnectionPhase.Recovering)
        {
            TransitionTo(ConnectionPhase.Disconnected);
            SshDisconnected?.Invoke();
        }
    }

    // Pure passthrough — relays the SshModule's elapsed-time heartbeat as
    // AppCoordinator-level SessionHeartbeat. Deliberately does NOT format
    // the elapsed into a status string. UI consumers format their own copy from the raw
    // TimeSpan so pluralisation/locale concerns stay at the UI layer.
    private void OnSshRecoveryHeartbeat(TimeSpan elapsed)
        => SessionHeartbeat?.Invoke(elapsed);

    // ── Snapshot ────────────────────────────────────────────────────

    private AppState BuildSnapshot() => new(
        Phase: _phase,
        IsWindowsTail: _isWindowsTail,
        HasTailSelected: _hasTailSelected,
        OnlineButNotReady: _pingModule?.OnlineButNotReady ?? false,
        SshConnected: _sshModule?.IsConnected ?? false,
        CcsSftpAvailable: _sshModule?.CcsSftpAvailable ?? false,
        CcsFtpAvailable: _sshModule?.CcsFtpAvailable ?? false,
        VncReady: _launchModule?.VncReady ?? false,
        RunningRemoteCommand: _remoteCommandModule?.RunningCommand,
        QuickLinksBusy: _quickLinksModule?.IsBusy ?? false
    );

    public void PublishSnapshot()
    {
        StateChanged?.Invoke(BuildSnapshot());
    }

    // ── Lifecycle ───────────────────────────────────────────────────

    public void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        ClearExpectedPowerAction();
        _sshModule?.Disconnect();
        if (!_lifetimeCts.IsCancellationRequested)
        {
            _lifetimeCts.Cancel();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();

        // Unsubscribe from SshModule events to prevent raise-after-dispose
        if (_sshModule is not null)
        {
            _sshModule.Connected -= OnSshModuleConnected;
            _sshModule.ConnectionFailed -= OnSshModuleConnectionFailed;
            _sshModule.ConnectionLost -= OnSshModuleConnectionLost;
            _sshModule.CcsAvailabilityChanged -= OnCcsAvailabilityChanged;
            _sshModule.RecoveryEnded -= OnSshRecoveryEnded;
            _sshModule.RecoveryHeartbeat -= OnSshRecoveryHeartbeat;
        }

        _lifetimeCts.Dispose();
    }

    private bool _disposed;

    public void ArmExpectedPowerAction(RemoteCommandKind kind)
    {
        if (kind is not RemoteCommandKind.Restart and not RemoteCommandKind.Shutdown)
            return;

        _expectedPowerAction = kind;
        _expectedPowerActionExpiresAt = _clock.GetUtcNow() + ExpectedPowerActionWindow;
    }

    public void CancelExpectedPowerAction(RemoteCommandKind kind)
    {
        if (_expectedPowerAction == kind)
            ClearExpectedPowerAction();
    }

    private RemoteCommandKind? TakeExpectedPowerAction()
    {
        var action = _expectedPowerAction;
        var expiresAt = _expectedPowerActionExpiresAt;
        _expectedPowerAction = null;
        _expectedPowerActionExpiresAt = default;

        return action is not null && _clock.GetUtcNow() <= expiresAt
            ? action
            : null;
    }

    private void ClearExpectedPowerAction()
    {
        _expectedPowerAction = null;
        _expectedPowerActionExpiresAt = default;
    }
}
