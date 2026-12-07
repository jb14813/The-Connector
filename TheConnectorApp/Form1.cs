using System.Diagnostics;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;

namespace TheConnectorApp;

/// <summary>
/// How a tails-CSV reload applies to the UI. Namespace-scoped (not nested in
/// Form1) so AutoRefreshGates and its tests can reference it.
/// </summary>
internal enum TailReloadMode
{
    /// <summary>Initial load at app startup — populates the dropdown, no reselect.</summary>
    StartupPopulate,
    /// <summary>User-initiated ↻ — full repaint + active-tab re-resolution.</summary>
    ManualActiveTabApply,
    /// <summary>
    /// CSV-poll apply (2026-06-09 spec §3.2): repaint always (forced past the
    /// selection lock), active-tab re-resolution only when unprotected, never
    /// steals focus.
    /// </summary>
    AutoRefresh
}

public partial class Form1 : Form
{
    private enum ActionState
    {
        Ping,
        Stop,
        Connect,
        Disconnect
    }

    private enum UiMode
    {
        Main,
        Credentials,
        Settings,
        QbAp,
        Rdp,
        Ftp,
        // 2026-09-09 (v7.10.0): the Copy companion's own logins.
        CopyStations
    }

    private readonly List<TailEntry> _allEntries = new();
    // 2026-05-08: Aligned 1:1 with _contexts. Slot at index i holds the
    // synthesized TailEntry for tab i if the user has committed a manual
    // tail/serial override on that tab; null otherwise. Form1 owns these
    // — ConnectionContext only stores the primitive HasManualTailOverride
    // flag and the override's tail/ip/isWindowsTail values.
    private readonly List<TailEntry?> _tabOverrideEntries = new();

    // 2026-05-11 (v7.0.11): Aligned 1:1 with _contexts. Slot at index i holds
    // the CSV TailEntry the user picked from the dropdown for tab i; null if
    // no CSV row is currently selected, or if the tab has been promoted to a
    // manual override. Display-only state — ConnectionContext is unchanged.
    //
    // Purpose: sentinel disambiguation. Two SN-Orphan rows share Tail
    // "SN-Orphan" with distinct IPs, and a manual IP edit on one tab makes
    // the (tail, ip) lookup miss in _allEntries. Without this cache the
    // ComputeTabDisplayLabel fallback would silently pick the *first*
    // sentinel row and show the wrong AssetID. With it, sentinel tabs
    // remember which specific CSV row the user actually selected.
    //
    // Set when a dropdown CSV row is accepted (TailDropdown_SelectedIndexChanged)
    // and when TryReloadTails reapplies a fresh CSV row. NOT set on manual
    // IP edit. Cleared on X / ClearTail and on override commit. Persists
    // across tab switches and CSV reloads where the exact (Tail, Ip) row
    // is still present.
    private readonly List<TailEntry?> _tabSelectedCsvEntries = new();

    // 2026-05-08: Returns the override entry for the active tab if one is
    // committed, otherwise the dropdown's current selection. Used at every
    // _currentTailEntry write site triggered by dropdown rebuild or tab switch
    // — without this, the override is clobbered to null whenever
    // _allEntries.FirstOrDefault(...) misses the synthesized tail.
    private TailEntry? ResolveActiveEntry(TailEntry? dropdownFallback)
    {
        // 2026-05-11 (v7.0.11): three-layer resolution.
        //   Layer 1: manual override slot (synthesized Tail, owns identity)
        //   Layer 2: cached selected CSV row (sentinel disambiguation,
        //            survives manual IP edits and tab switches)
        //   Layer 3: dropdown fallback (current SelectedItem)
        // Layer 2 is what saves the wrong-AssetID bug Codex flagged: without
        // it, manual-IP-edit on an SN-Orphan tab would make ResolveContextCsvEntry's
        // tail-only fallback pick the first matching sentinel row.
        if (_activeTabIndex >= 0
            && _activeTabIndex < _tabOverrideEntries.Count
            && _tabOverrideEntries[_activeTabIndex] is { } overrideEntry)
        {
            return overrideEntry;
        }
        if (_activeTabIndex >= 0
            && _activeTabIndex < _tabSelectedCsvEntries.Count
            && _tabSelectedCsvEntries[_activeTabIndex] is { } cachedEntry)
        {
            return cachedEntry;
        }
        return dropdownFallback;
    }

    // 2026-05-11 (v7.0.7): Resolves the CSV row that corresponds to a context's
    // current state. Prefers (Tail, TargetIp) so sentinel rows (SN-Orphan,
    // Rochester) are disambiguated by IP — without this, two SN-Orphan tabs
    // would both rehydrate to the *first* matching CSV row on tab-switch /
    // dropdown rebuild, which is wrong (AssetID would mismatch the actually
    // selected device). Falls back to tail-only if (tail, ip) misses, which
    // preserves the v7.0.6 behavior in the manual-IP-edit edge case. Used by
    // ComputeTabDisplayLabel and by the rehydration sites updated in Task 4.
    private TailEntry? ResolveContextCsvEntry(ConnectionContext ctx)
    {
        if (string.IsNullOrEmpty(ctx.Tail)) return null;
        var ip = ctx.TargetIp ?? string.Empty;
        var match = _allEntries.FirstOrDefault(e =>
            string.Equals(e.Tail, ctx.Tail, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Ip, ip, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;
        // Fallback: tail-only. Matches v7.0.6 lookup behavior — degrades
        // gracefully when (Tail, TargetIp) misses (e.g., user did manual
        // IP edit on a sentinel tab before committing a tail override).
        return _allEntries.FirstOrDefault(e =>
            string.Equals(e.Tail, ctx.Tail, StringComparison.OrdinalIgnoreCase));
    }

    // 2026-05-11 (v7.0.11): Computes the visible tab label for a given context.
    // Layer order (mirrors ResolveActiveEntry's three-layer scheme):
    //   1. Non-sentinel ctx.Tail → return as-is (covers overridden tabs whose
    //      synth.Tail is the user-typed value, and all normal aircraft).
    //   2. Sentinel ctx.Tail + cached CSV row for this tab → cached AssetId.
    //      This is the disambiguation path that survives manual IP edits.
    //   3. Sentinel + no cache + exact (tail, ip) match in _allEntries →
    //      match.AssetId. Covers the rare fresh-after-restart case where the
    //      tab has a sentinel selection without a populated cache slot.
    //   4. Fallback: literal sentinel tail. No tail-only fallback — refusing
    //      to guess at an AssetID prevents the wrong-AssetID failure mode
    //      (where two SN-Orphan rows share Tail and tail-only would pick
    //      whichever comes first in _allEntries).
    private string ComputeTabDisplayLabel(ConnectionContext ctx, int tabIndex)
    {
        var tail = ctx.Tail;
        if (string.IsNullOrEmpty(tail)) return "New";
        if (!TailEntry.TailIsSentinel(tail)) return tail;

        // Layer 2: cached CSV row.
        if (tabIndex >= 0
            && tabIndex < _tabSelectedCsvEntries.Count
            && _tabSelectedCsvEntries[tabIndex] is { } cached
            && !string.IsNullOrEmpty(cached.AssetId))
        {
            return cached.AssetId;
        }

        // Layer 3: exact (tail, ip) lookup. No fallback if it misses.
        var match = _allEntries.FirstOrDefault(e =>
            string.Equals(e.Tail, tail, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Ip, ctx.TargetIp ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        if (match is not null && !string.IsNullOrEmpty(match.AssetId))
        {
            return match.AssetId;
        }

        // Layer 4: literal sentinel.
        return tail;
    }

    private readonly List<ConnectionContext> _contexts = new();
    private int _activeTabIndex = -1;
    private bool _suppressTailSelectionChanged;
    private bool _suppressSearchChanged;
    private readonly CancellationTokenSource _appLifetimeCts = new();
    private TabStripControl _tabStrip = null!;
    private readonly string[] _workingDots = { ".", "..", "..." };
    private Image? _qbIcon;
    private Image? _apIcon;
    private Image? _flightAwareIcon;
    private Image? _meridianIcon;
    private string _appTitle = null!;
    private int _dotIndex;
    private string _workingPrefix = "Working";
    private TailEntry? _currentTailEntry;
    private string? _currentTargetIp;
    private ActionState _actionState = ActionState.Ping;
    private bool _isExiting;
    private bool _exitingFromTray;
    private bool _ownedResourcesDisposed;
    private TailCopyFilter? _tailCopyFilter;
    private string? _vncPassword;
    private Label? _vncPasswordLabel;
    private TextBox? _vncPasswordBox;
    private UiMode _uiMode = UiMode.Main;
    private QuickLinksModule? _quickLinksModule;
    private Panel? _qbApPanel;
    private TextBox? _qbUsernameBox;
    private TextBox? _qbPasswordBox;
    private TextBox? _apUsernameBox;
    private TextBox? _apPasswordBox;
    private Button? _qbApSaveButton;
    // 2026-09-09 (v7.10.0): Copy-Stations page, built in code like the QB+AP page
    // so Form1.Designer.cs is untouched. The Copy Station login serves SSH and
    // VNC; the _copyRdp boxes hold the Organization login.
    private Panel? _copyStationsPanel;
    private TextBox? _copyStationUserBox;
    private TextBox? _copyStationPassBox;
    private TextBox? _copyRdpUserBox;
    private TextBox? _copyRdpPassBox;
    private Button? _copyStationsSaveButton;
    private Button? _copyStationsBackButton;
    private const int LayoutMargin = 12;
    private static readonly Size DesignMainFullSize = new Size(529, 304);
    private static readonly Size DesignMainCompactSize = new Size(529, 264);
    private static readonly Size DesignSettingsSize = new Size(520, 0);
    private Size _mainFullClientSize;
    private Size _mainCompactClientSize;
    private Size _settingsClientSize;
    private Size _currentMainClientSize;
    private int _contentRight;
    private int _credentialsBaseY;
    private int _quickLinksBaseY;
    private int _quickLinksSecondRowBaseY;
    private int _quickLinksRowSpacing;
    private bool _clientAreaResizeEnabled;
    private readonly ToolTip _copyToolTip = new() { IsBalloon = false };
    private TrayManager _trayManager = null!;
    private Icon? _applicationIcon;
    private ContextMenuStrip? _gearMenu;
    private bool _minimizeToTray = true;
    // Spec §4.8 (csv-freshness/daily-update design): Settings → Other toggles, both default ON.
    private bool _updateCheckOnStartup = true;
    private bool _dailyUpdateCheck = true;
    // Tracks the installer path as of the most recent Settings save so we only
    // fire RunRetryCheck when the path actually changed (review P1 round 2: every
    // checkbox save must NOT reach RunRetryCheck, which bypasses toggles/date gate).
    private string? _lastRetriedInstallerPath;
    private bool _mapAllDrives = true;
    private bool _suppressRdpResolutionEvent;
    private bool _rdpSmartSizing = true;
    private bool _rdpClipboardEnabled = true;
    private bool _rdpAutoReconnect = true;
    private string _rdpResolutionKey = "auto";
    private readonly (string Key, string Label, int? Width, int? Height)[] _rdpResOptions =
    [
        ("auto", "Auto (fit to display)", null, null),
        ("1280x720", "1280 x 720", 1280, 720),
        ("1600x900", "1600 x 900", 1600, 900),
        ("1920x1080", "1920 x 1080", 1920, 1080),
        ("2560x1440", "2560 x 1440", 2560, 1440)
    ];
    private readonly List<string> _rdpExtraFolders = new();
    private string? _csvPathOverride;
    private string? _installerPathOverride;
    private string? _ftpLocalPath;
    private string? _ccsFtpLocalPath;
    private bool _ftpEnsureTailFolder;
    private bool _ftpCreateDailyFolders;
    // v6.4.0 log retention — populated from settings.json, passed through on Save.
    // Not exposed in the settings UI yet (power-user JSON knob only).
    private int _logMaxSizeMB = 10;
    private int _logMaxBackups = 20;
    private int _logErrorBackups = 50;
    private string _logLevel = "info";
    // 2026-05-11 (v7.0.16): custom chime paths. null = use SystemSounds
    // default for this slot. Persisted in SettingsData; preloaded into
    // SoundModule at app startup via TrySetChime (see Task 10).
    private string? _readyChimePath;
    private string? _troubleChimePath;
    // Set while LoadSettingsUi / LoadFtpSettingsUi are programmatically assigning
    // control state. CheckedChanged/SelectedIndexChanged handlers early-return when
    // this is true so they don't call SaveSettings → PublishSnapshot mid-init, which
    // cascades through every ConnectionContext and has crashed the app in the past
    // (commit 13583fe). Every handler on the settings + ftp panels must check it.
    private bool _loadingSettingsUi;
    private AppState? _lastAppState;
    private Button? _savedFocusButton;
    private StartupModule _startupModule = null!;
    // 2026-06-09 spec §3: background CSV change poll (Part A). Owned by Form1;
    // disposed only on the real-exit path (survives tray-minimize).
    private CsvRefreshService? _csvRefreshService;
    private MessagingModule _messagingModule = null!;
    private SoundModule _soundModule = null!;
    private ProcessLauncherModule _processLauncher = null!;
    private readonly PortManager _portManager = new();
    // 2026-05-11 (v7.0.16): startup-preload failures collected for the
    // post-shown MessageBox. Cleared after the dialog dismisses so a
    // later programmatic re-preload (none exists yet) wouldn't re-warn
    // about the same paths.
    private readonly List<(string SlotName, string Path, string Error)> _chimeStartupFailures = new();


    private bool IsSelectionLocked =>
        (_activeTabIndex >= 0 && (
            ActiveContext.IsSelectionLocked ||
            // 2026-04-28: Phase check covers the gap between TransitionTo(Recovering)
            // and StartAutoRecovery. The phase transition fires UI events (→
            // UpdateSessionButtons → UpdateSelectionLock) before _autoRecovering
            // is set, so without this the dropdown / search / refresh button
            // were left visually enabled for the whole recovery window even
            // though their handlers would reject input.
            IpRefreshProtection.IsProtected(ActiveContext.Phase))) ||
        (_quickLinksModule?.IsBusy ?? false);
    private bool IsWindowsTail =>
        TryGetActiveContext(out var context) && context.IsWindowsTail;

    public Form1()
    {
        InitializeInfrastructure();
        InitializeConnection();

        InitializeComponent();
        InitializeCompanionDock();      // v7.9.2: before either companion registers a slot
        InitializeFleetTracker();
        InitializeCopyStations();        // v7.9.2: slot 1
        InitializeIpOverrideEditing();
        InitializeTailOverrideEditing();   // 2026-05-08
        // Set the title bar icon from the exe's embedded PE resource (ApplicationIcon
        // in csproj embeds it, but WinForms doesn't load it into Form.Icon automatically).
        _applicationIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        if (_applicationIcon != null) Icon = _applicationIcon;
        _tailCopyFilter = new TailCopyFilter(this);
        Application.AddMessageFilter(_tailCopyFilter);
        _vncPasswordLabel = new Label { Text = "VNC Password", AutoSize = true };
        // 2026-05-21: TabIndex 6 puts VNC between rdpPasswordBox (5) and
        // credentialSaveButton (now 7). Without an explicit index, the
        // box defaulted to 0 and tabbed in the wrong order.
        _vncPasswordBox = new TextBox { UseSystemPasswordChar = true, TabIndex = 6 };
        _vncPasswordBox.Leave += (_, _) => PersistVncPassword();
        credentialPanel.Controls.Add(_vncPasswordLabel);
        credentialPanel.Controls.Add(_vncPasswordBox);
        credentialPanel.Resize += (_, _) => LayoutCredentialsPanel();
        settingsPanel.AutoScroll = false;
        settingsPanel.Resize += (_, _) => LayoutSettingsPanel();
        rdpPanel.AutoScroll = false;
        rdpPanel.Resize += (_, _) => LayoutRdpPanel();
        ftpPanel.AutoScroll = false;
        ftpPanel.Resize += (_, _) => LayoutFtpPanel();
        InitializeRdpResolutionOptions();
        Text = _appTitle;
        AutoScroll = false;
        InitializeScaledSizes();
        _currentMainClientSize = _mainFullClientSize;
        BuildQbApPanel();
        BuildCopyStationsPanel();   // v7.10.0
        BuildCopyLinkButtons();     // v7.11.3
        LoadQuickbaseIcon();
        LoadAssetPandaIcon();
        LoadFlightAwareIcon();
        LoadMeridianIcon();
        ApplyQuickbaseIcons();
        ApplyAssetPandaIcon();
        ApplyFlightAwareIcon();
        ApplyMeridianIcon();
        // Re-apply layout after WinForms finishes any PerMonitorV2 DPI resize.
        // The form owns extra manual client-size math, so the automatic top-level
        // DPI resize can otherwise leave a large blank area around unscaled child
        // controls when crossing monitors.
        DpiChanged += (_, _) => BeginInvoke(ApplyDpiChangedLayout);
        LayoutSettingsPanel();
        LayoutRdpPanel();
        LoadSettings();
        _startupModule.RunStartupTasks();
        CreateCsvRefreshService();     // construct (not started) so we can stamp before the parse
        // Stamp BEFORE LoadTails' parse — the seed must never describe a file
        // state newer than what lands on screen (review P2).
        var csvPreLoadSig = _csvRefreshService!.StatCurrent();
        // Seed the stamp ONLY if the startup parse succeeded: a present-but-
        // invalid CSV (bad headers, transient read lock) can stat fine yet
        // throw in LoadFromCsv — seeding its signature would mark the bad file
        // "applied" and the poll would never retry it (review P2 round 2).
        var csvLoaded = LoadTails();
        _csvRefreshService.SeedBaseline(csvLoaded ? csvPreLoadSig : null, _allEntries.Count > 0);
        _csvRefreshService.Start();
        StartCopyInventory();          // v7.9.3: after LoadSettings so the sibling path resolves against the saved CsvPath
        _lastAppState = ActiveContext.CurrentState;
        UpdateSessionButtons();
        _tabStrip = new TabStripControl { Dock = DockStyle.Top, Height = TabBarH };
        _tabStrip.TabClicked += i => SwitchTab(i);
        _tabStrip.TabCloseClicked += i => CloseTab(i);
        _tabStrip.PlusClicked += () => CreateBlankTab();
        Controls.Add(_tabStrip);
        RefreshTabStrip();

        ShowMode(UiMode.Main);

        InitializeAppModules();
        PreloadChimes();
        InitializeUiLayout();
    }

    private void InitializeInfrastructure()
    {
        _messagingModule = new MessagingModule(SynchronizationContext.Current, ownerProvider: () => this);
        _soundModule = new SoundModule();
        _processLauncher = new ProcessLauncherModule(_messagingModule);
        _trayManager = new TrayManager(this);
        _startupModule = new StartupModule(
            getInstallerPath: () => _installerPathOverride,
            startupCheckEnabled: () => _updateCheckOnStartup,
            dailyCheckEnabled: () => _dailyUpdateCheck,
            lifetimeToken: _appLifetimeCts.Token);
        _appTitle = ResolveAppTitle();
    }

    private void InitializeConnection()
    {
        var ctx = new ConnectionContext(
            SynchronizationContext.Current,
            _processLauncher,
            _portManager);

        ctx.UpdateSettings(BuildCurrentSettings());
        SubscribeGlobal(ctx);
        SubscribeActive(ctx);
        _contexts.Add(ctx);
        _tabOverrideEntries.Add(null);   // 2026-05-08: slot for the initial tab
        _tabSelectedCsvEntries.Add(null); // 2026-05-11 (v7.0.11): sentinel cache slot
        _tabSelectionKinds.Add(TabSelectionKind.Aircraft); // 2026-09-09 (v7.10.0): selection-kind slot for the initial tab
        _activeTabIndex = 0;
    }

    private ConnectionSettings BuildCurrentSettings() => new(
        FtpLocalPath: _ftpLocalPath,
        CcsFtpLocalPath: _ccsFtpLocalPath,
        FtpEnsureTailFolder: _ftpEnsureTailFolder,
        FtpCreateDailyFolders: _ftpCreateDailyFolders
    );

    private readonly Dictionary<ConnectionContext, Action<string, string, Action, Action>> _confirmHandlers = new();

    private void OnPhaseTransitionedGlobal(ConnectionContext ctx, ConnectionPhase from, ConnectionPhase to)
    {
        _soundModule.OnPhaseTransitioned(from, to);
        // Re-evaluate ipBox.ReadOnly when the *active* tab transitions phase
        // (e.g., entering Recovering must lock the field; leaving it unlocks).
        // Other tabs' transitions don't affect the active ipBox lock state.
        if (_activeTabIndex >= 0 && ReferenceEquals(ctx, ActiveContext))
        {
            UpdateIpBoxReadOnly();
            UpdateTailEditButtonState();   // 2026-05-08
        }
        if ((to == ConnectionPhase.Ready || (from == ConnectionPhase.Recovering && to == ConnectionPhase.Connected))
            && _trayManager.IsHidden)
        {
            var tail = ctx.Tail ?? "Unknown";
            var msg = from == ConnectionPhase.Recovering
                ? $"{tail} has reconnected."
                : $"{tail} is ready to connect.";
            _trayManager.ShowBalloon("Connection Ready", msg);
        }
    }

    private readonly Dictionary<ConnectionContext, Action<ConnectionPhase, ConnectionPhase>> _phaseHandlers = new();

    private void SubscribeGlobal(ConnectionContext ctx)
    {
        var phaseHandler = (ConnectionPhase from, ConnectionPhase to) =>
            OnPhaseTransitionedGlobal(ctx, from, to);
        _phaseHandlers[ctx] = phaseHandler;
        ctx.PhaseTransitioned += phaseHandler;
        ctx.PingReplyObserved += OnPingReplyObservedGlobal;
        ctx.MessageRequested += OnMessageRequested;
        ctx.HostKeyPromptRequested += OnHostKeyPromptRequested;
        var handler = (string title, string text, Action onYes, Action onNo) =>
            OnConfirmRequested(ctx, title, text, onYes, onNo);
        _confirmHandlers[ctx] = handler;
        ctx.ConfirmRequested += handler;
    }

    private void UnsubscribeGlobal(ConnectionContext ctx)
    {
        if (_phaseHandlers.Remove(ctx, out var phaseHandler))
            ctx.PhaseTransitioned -= phaseHandler;
        ctx.PingReplyObserved -= OnPingReplyObservedGlobal;
        ctx.MessageRequested -= OnMessageRequested;
        ctx.HostKeyPromptRequested -= OnHostKeyPromptRequested;
        if (_confirmHandlers.Remove(ctx, out var handler))
            ctx.ConfirmRequested -= handler;
    }

    private void SubscribeActive(ConnectionContext ctx)
    {
        ctx.StateChanged += OnStateChanged;
        ctx.StatusChanged += OnStatusChanged;
        ctx.PingTimeChanged += OnPingTimeChanged;
        ctx.AnimationRequested += OnAnimationRequested;
        ctx.AnimationStopped += OnAnimationStopped;
    }

    private void UnsubscribeActive(ConnectionContext ctx)
    {
        ctx.StateChanged -= OnStateChanged;
        ctx.StatusChanged -= OnStatusChanged;
        ctx.PingTimeChanged -= OnPingTimeChanged;
        ctx.AnimationRequested -= OnAnimationRequested;
        ctx.AnimationStopped -= OnAnimationStopped;
    }

    private void OnStateChanged(AppState state)
    {
        _lastAppState = state;
        UpdateSessionButtons();
    }

    private void OnStatusChanged(string text, StatusKind kind)
    {
        statusLabel.Text = text;
        statusLabel.ForeColor = kind switch
        {
            StatusKind.Error => Color.DarkRed,
            StatusKind.CheckingSsh or StatusKind.CheckingRdp => Color.SteelBlue,
            StatusKind.Success => Color.Green,
            StatusKind.Disabled => Color.DarkGray,
            _ => Color.Goldenrod
        };
    }

    private void OnPingTimeChanged(long? ms)
    {
        pingTimeLabel.Text = ms.HasValue ? $"{ms.Value} ms" : string.Empty;
    }

    private void OnAnimationRequested(string prefix) => StartWorkingAnimation(prefix);
    private void OnAnimationStopped() => StopWorkingAnimation();

    private void OnMessageRequested(string title, string text, MessageSeverity severity)
    {
        switch (severity)
        {
            case MessageSeverity.Error: _messagingModule.ShowError(title, text); break;
            case MessageSeverity.Warning: _messagingModule.ShowWarning(title, text); break;
            case MessageSeverity.Info: _messagingModule.ShowInfo(title, text); break;
        }
    }

    private void OnConfirmRequested(ConnectionContext sourceCtx, string title, string text, Action onYes, Action onNo)
    {
        int tabIndex = _contexts.IndexOf(sourceCtx);
        if (tabIndex >= 0 && tabIndex != _activeTabIndex)
            SwitchTab(tabIndex);
        if (_messagingModule.Confirm(title, text)) onYes();
        else onNo();
    }

    private SshHostKeyPromptDecision OnHostKeyPromptRequested(SshHostKeyPromptRequest request)
    {
        var title = request.Kind == SshHostKeyPromptKind.Changed
            ? "SSH Host Key Changed"
            : "Trust New SSH Host Key?";

        var existing = request.ExistingEntries.FirstOrDefault();
        var previous = existing is null
            ? string.Empty
            : $"\nPrevious key:\n{existing.KeyType} {existing.Base64Key}\n";

        var text =
            $"{(request.Kind == SshHostKeyPromptKind.Changed ? "The SSH host key has changed." : "This SSH host key is not trusted yet.")}\n\n" +
            $"Device: {request.Identity.DisplayName}\n" +
            $"Host: {request.Identity.NetworkHost}:{request.Identity.NetworkPort}\n" +
            $"Known-hosts entry: {request.Identity.KnownHostName}\n" +
            $"Algorithm: {request.PresentedKey.KeyType}\n" +
            previous +
            $"\nNew fingerprint:\nSHA256:{request.PresentedKey.FingerprintSha256}\n\n" +
            "Only accept this if the aircraft/server was intentionally replaced, reimaged, or updated. " +
            "If you did not expect this change, choose No and contact support.\n\n" +
            "Accept this key and update known_hosts?";

        return _messagingModule.ConfirmWarning(title, text)
            ? SshHostKeyPromptDecision.Accept
            : SshHostKeyPromptDecision.Reject;
    }

    // InitializeNetworkModules and InitializeLaunchModules removed —
    // all per-connection module creation + event wiring is now in ConnectionContext.

    private void InitializeAppModules()
    {
        _quickLinksModule = new QuickLinksModule(SynchronizationContext.Current);
        foreach (var ctx in _contexts)
            ctx.RegisterQuickLinksModule(_quickLinksModule);
        AssistantManager? assistant = new(SynchronizationContext.Current);
        try
        {
            _quickLinksModule.InitializeAssistant(assistant);
            assistant = null; // QuickLinksModule now owns and disposes it.
        }
        finally
        {
            assistant?.Dispose();
        }
        _quickLinksModule.SessionStatusChanged += () => UpdateAssistantIndicators();
        _quickLinksModule.BusyChanged += () =>
        {
            foreach (var c in _contexts) c.NotifyQuickLinksBusyChanged();
            UpdateQuickLinkButtons(_currentTailEntry is not null);
            UpdateSelectionLock();
        };
        _quickLinksModule.MessageRequested += (msg, title, isError) =>
        {
            if (isError) _messagingModule.ShowError(title, msg);
            else _messagingModule.ShowInfo(title, msg);
        };

        var (qbUser, qbPass, apUser, apPass) = ResolveAssistantCredsFromUi();
        _quickLinksModule.SetCredentials(qbUser, qbPass, apUser, apPass);
        _ = _quickLinksModule.WarmUpAsync()
            .ContinueWith(t => AssistantLogger.Error("WarmUpAsync failed", t.Exception?.InnerException), TaskContinuationOptions.OnlyOnFaulted);
    }

    // Startup-only chime preload. For each persisted path, attempt
    // SoundModule.TrySetChime — on failure, fall back to system default
    // for this run and record the failure for the post-shown MessageBox.
    // Persisted paths in SettingsData are NOT modified on failure: next
    // launch retries the same paths and re-warns if still broken.
    private void PreloadChimes()
    {
        var slots = new (ChimeSlot Slot, string? Path, string Label)[]
        {
            (ChimeSlot.Ready,   _readyChimePath,   "Ready/Online"),
            (ChimeSlot.Trouble, _troubleChimePath, "Disconnect"),
        };
        foreach (var (slot, pathFromSettings, label) in slots)
        {
            if (string.IsNullOrWhiteSpace(pathFromSettings)) continue;
            if (!_soundModule.TrySetChime(slot, pathFromSettings, out var err))
            {
                _soundModule.UseDefaultForThisRun(slot);
                _chimeStartupFailures.Add((label, pathFromSettings, err));
            }
        }
    }

    private void InitializeUiLayout()
    {
        MakeStatusDotsCircular();
        _trayManager.Initialize(_appTitle, _applicationIcon);
        _trayManager.ExitRequested += ExitFromTray;
        _trayManager.RegisterShowEvent();
        InitializeGearMenu();
        statusLabel.AutoSize = false;
        statusLabel.AutoEllipsis = true;
        statusLabel.Height = TextRenderer.MeasureText("Ag", statusLabel.Font).Height;
        mainPanel.Resize += (_, _) => LayoutStatusRow();
        statusLabel.SizeChanged += (_, _) => LayoutStatusRow();
        statusLabel.TextChanged += (_, _) => LayoutStatusRow();
        pingTimeLabel.SizeChanged += (_, _) => LayoutStatusRow();
        pingTimeLabel.TextChanged += (_, _) => LayoutStatusRow();
    }

    private bool LoadTails()
    {
        // Returns the TryReloadTails result so the constructor can seed the
        // CsvRefreshService baseline correctly (seed null on failure — a
        // present-but-invalid CSV must not be marked "applied", review P2 round 2).
        if (!TryReloadTails(silent: false, TailReloadMode.StartupPopulate))
        {
            ShowCsvMissingState();
            return false;
        }
        return true;
    }

    /// <summary>
    /// Constructs (does NOT start) the background CSV poll (2026-06-09 spec
    /// §3.3). Runs on the UI thread post-InitializeComponent so
    /// SynchronizationContext.Current is the WinForms context. The ctor then
    /// stamps the file, runs LoadTails, seeds with that PRE-parse stamp
    /// (review P2), and Start()s — a failed startup load seeds empty and the
    /// poll self-heals the list as soon as the share comes back.
    /// </summary>
    private void CreateCsvRefreshService()
    {
        var ui = SynchronizationContext.Current;
        _csvRefreshService = new CsvRefreshService(new CsvRefreshServiceOptions
        {
            PostToUi = action =>
            {
                // SyncContext.Post (house convention — PingModule/MessagingModule)
                // doesn't throw on a destroyed handle, unlike Form.BeginInvoke
                // (review M4); the apply below still re-checks form state.
                // Returns false when nothing was queued so the service re-opens
                // _applyPending instead of wedging (review P2 round 2).
                if (ui is null) return false;
                ui.Post(_ =>
                {
                    try { action(); }
                    catch (Exception ex) { Services.AssistantLogger.Error("CSV auto-refresh apply failed", ex); }
                }, null);
                return true;
            },
            ApplyOnUi = fresh =>
            {
                // A stale queued apply landing during teardown is a safe no-op
                // (TrayManager.cs:93 precedent).
                if (_isExiting || IsDisposed || !IsHandleCreated) return false;
                // Don't collapse a dropdown the user is browsing — defer; the
                // unpublished signature retries next tick (spec §3.6).
                if (tailDropdown.DroppedDown) return false;
                // Live C1 guard at the authoritative point: re-check against
                // the real list so a torn-empty parse never wipes a visible
                // non-empty list. Deferring leaves the signature unpublished;
                // the poll retries once the file is whole.
                if (fresh.Count == 0 && _allEntries.Count > 0) return false;
                return TryReloadTails(silent: true,
                    TailReloadMode.AutoRefresh, preloaded: fresh);
            },
        });
    }

    private void ShowCsvMissingState()
    {
        searchBox.Enabled = false;
        searchClearButton.Enabled = false;
        tailDropdown.Enabled = false;
        actionButton.Enabled = false;
        ftpButton.Enabled = false;

        vncButton.Enabled = false;
        routerButton.Enabled = false;
        sfcsButton.Enabled = false;
        dplButton.Enabled = false;
        evmxButton.Enabled = false;
        mxoButton.Enabled = false;
        pclButton.Enabled = false;
        assetPandaButton.Enabled = false;
        flightAwareButton.Enabled = false;
        logsButton.Enabled = false;
        usernameBox.Enabled = false;
        passwordBox.Enabled = false;
        statusLabel.Text = "CSV missing. Add it, then click Refresh.";
        statusLabel.ForeColor = Color.DarkGray;
        // 2026-05-08: route through the single owner.
        UpdateTailEditButtonState();
        csvPathBox.Enabled = true;
        csvBrowseButton.Enabled = true;
    }

    private void EnableUi()
    {
        searchBox.Enabled = true;
        searchClearButton.Enabled = true;
        // 2026-05-08: route through the single owner.
        UpdateTailEditButtonState();
        tailDropdown.Enabled = true;
        actionButton.Enabled = true;
        ftpButton.Enabled = true;

        vncButton.Enabled = true;
        routerButton.Enabled = true;
        sfcsButton.Enabled = true;
        // Quick link buttons (QB, AP, FlightAware, Logs) are managed by
        // UpdateQuickLinkButtons via UpdateSessionButtons below — they must
        // respect session-ready state rather than being blanket-enabled.
        usernameBox.Enabled = true;
        passwordBox.Enabled = true;
        UpdateSessionButtons();
    }

    private void RefreshTailDropdown(
        string filter,
        bool isUserFiltering = false,
        bool forceWhenLocked = false,
        bool updateButtons = true)
    {
        if (IsSelectionLocked && !forceWhenLocked) return;

        _suppressTailSelectionChanged = true;
        try
        {
            tailDropdown.DataSource = null;
            IEnumerable<TailEntry> filtered = _allEntries;
            if (!string.IsNullOrWhiteSpace(filter))
            {
                // 2026-05-11 (v7.0.7): for sentinel-tail rows (SN-Orphan,
                // Rochester) the dropdown displays AssetId in the tail position
                // — let search match that too so typing the visible '29962'
                // finds the SN-Orphan row whose AssetId is '29962'. Normal
                // aircraft rows don't display AssetId, so we keep their filter
                // tail-only.
                filtered = filtered.Where(e =>
                    e.Tail.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || (TailEntry.TailIsSentinel(e.Tail)
                        && !string.IsNullOrEmpty(e.AssetId)
                        && e.AssetId.Contains(filter, StringComparison.OrdinalIgnoreCase)));
            }

            var list = filtered.ToList();
            // 2026-09-09 (v7.9.4): a Copy selection is a real cached TailEntry that
            // is not part of the aircraft report. Append the active tab's cached
            // row (display only, never _allEntries) so the DropDownList shows it
            // exactly like a selected aircraft; other tabs' rebuilds omit it.
            if (_activeTabIndex >= 0
                && _activeTabIndex < _tabSelectedCsvEntries.Count
                && _tabSelectedCsvEntries[_activeTabIndex] is { } cachedForDisplay
                && !_allEntries.Contains(cachedForDisplay)
                && !list.Contains(cachedForDisplay))
            {
                list.Add(cachedForDisplay);
            }
            tailDropdown.DisplayMember = nameof(TailEntry.Display);
            tailDropdown.ValueMember = nameof(TailEntry.Tail);
            tailDropdown.DataSource = list;

            if (_activeTabIndex >= 0 && ActiveContext.Tail is not null)
            {
                // 2026-05-11 (v7.0.7): disambiguate sentinels by IP. Without
                // this, two SN-Orphan rows in `list` would always rehydrate to
                // the first. Tail-only fallback preserves v7.0.6 behavior in
                // the IP-overridden edge case.
                var activeIp = ActiveContext.TargetIp ?? string.Empty;
                var match = list.FindIndex(e =>
                    string.Equals(e.Tail, ActiveContext.Tail, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Ip, activeIp, StringComparison.OrdinalIgnoreCase));
                if (match < 0)
                {
                    match = list.FindIndex(e =>
                        string.Equals(e.Tail, ActiveContext.Tail, StringComparison.OrdinalIgnoreCase));
                }
                tailDropdown.SelectedIndex = match >= 0 ? match : -1;
                _currentTailEntry = ResolveActiveEntry(tailDropdown.SelectedItem as TailEntry);
            }
            else
            {
                tailDropdown.SelectedIndex = -1;
                _currentTailEntry = ResolveActiveEntry(null);
            }
        }
        finally
        {
            _suppressTailSelectionChanged = false;
        }

        // Auto-select: only user-driven filtering, blank tab, exactly one result
        if (isUserFiltering && _activeTabIndex >= 0 && ActiveContext.Tail is null
            && tailDropdown.Items.Count == 1)
        {
            tailDropdown.SelectedIndex = 0;
            // Suppression OFF — intentionally fires TailDropdown_SelectedIndexChanged
        }

        if (updateButtons)
            UpdateSessionButtons();
    }

    private void CredentialsButton_Click(object? sender, EventArgs e)
    {
        if (_gearMenu is not null)
        {
            var location = credentialsButton.PointToScreen(new Point(0, credentialsButton.Height));
            _gearMenu.Show(location);
        }
    }

    private void SearchBox_TextChanged(object? sender, EventArgs e)
    {
        if (_suppressSearchChanged) return;
        RefreshTailDropdown(searchBox.Text, isUserFiltering: true);
    }

    private void SearchClearButton_Click(object? sender, EventArgs e)
    {
        ClearFleetTrackerSelectionHighlight();

        _suppressSearchChanged = true;
        searchBox.Text = string.Empty;
        _suppressSearchChanged = false;

        // 2026-05-08: If the active tab has a manual tail override, force-exit
        // any in-progress editor so the dropdown returns, then drop the
        // override slot. ClearTail below resets both context flags so Form1's
        // _tabOverrideEntries[active] and the context stay in sync.
        if (_tailEditModeActive)
        {
            ExitToNormal();
        }
        if (_activeTabIndex >= 0
            && _activeTabIndex < _tabOverrideEntries.Count)
        {
            _tabOverrideEntries[_activeTabIndex] = null;
        }
        // 2026-05-11 (v7.0.11): X is a full reset — clear the sentinel
        // selection cache so a later sentinel re-pick can't accidentally
        // resurrect the prior tab's AssetID identity.
        if (_activeTabIndex >= 0
            && _activeTabIndex < _tabSelectedCsvEntries.Count)
        {
            _tabSelectedCsvEntries[_activeTabIndex] = null;
        }
        // 2026-05-10 (v7.0.2): also force-hide the override boxes when the
        // tab was in Override displayed (boxes visible read-only). The earlier
        // _tailEditModeActive branch only covered Editing; without this, X
        // cleared the data layer but boxes stayed on screen until next ping.
        SyncTailEditDisplayForActiveTab();

        // X is a deliberate reset — clear tail selection too
        ActiveContext.ClearTail();
        SetActiveTabSelectionKind(TabSelectionKind.Aircraft); // 2026-09-09 (v7.9.2): cleared tab is no longer a Copy selection
        _currentTailEntry = null;
        _currentTargetIp = null;

        RefreshTailDropdown(string.Empty, isUserFiltering: false);
        ipBox.Text = string.Empty;
        pingTimeLabel.Text = string.Empty;
        SetActionState(ActionState.Ping);
        actionButton.Enabled = true;
        UpdateSessionButtons();
        RefreshTabStrip();
    }

    private void TailRefreshButton_Click(object? sender, EventArgs e)
    {
        // 2026-05-08: state-aware dispatcher (see spec "Pencil button dispatch").
        // - No tail selected → refresh CSV (legacy behavior).
        // - Tail selected, !IsSelectionLocked, NOT in Editing → enter Editing.
        // - In Editing → commit (Enter/Leave path).
        // - IsSelectionLocked → button is disabled by UpdateTailEditButtonState,
        //   so this handler should not fire; defensive no-op.
        if (_activeTabIndex < 0)
        {
            // Safety — no active tab somehow. Fall through to legacy refresh.
            if (!CanRefreshCsv()) return;
            // Stamp BEFORE the reload (review P2): if the file changes mid-reload
            // the stamp stays stale and the poll re-applies the newer file next tick.
            var preSig = _csvRefreshService?.StatCurrent();
            if (TryReloadTails(silent: false,
                    TailReloadMode.ManualActiveTabApply))
            {
                // Publish the PRE-reload stamp — never a post-parse stat.
                _csvRefreshService?.NotifyApplied(preSig, _allEntries.Count > 0);
            }
            return;
        }

        var hasOverride = _activeTabIndex < _tabOverrideEntries.Count
            && _tabOverrideEntries[_activeTabIndex] is not null;
        var hasTail = _currentTailEntry is not null;

        // Refresh path — no tail selected, no override on this tab.
        if (!hasTail && !hasOverride)
        {
            if (!CanRefreshCsv()) return;
            // Stamp BEFORE the reload (review P2): if the file changes mid-reload
            // the stamp stays stale and the poll re-applies the newer file next tick.
            var preSig = _csvRefreshService?.StatCurrent();
            if (TryReloadTails(silent: false,
                    TailReloadMode.ManualActiveTabApply))
            {
                // Publish the PRE-reload stamp — never a post-parse stat.
                _csvRefreshService?.NotifyApplied(preSig, _allEntries.Count > 0);
            }
            return;
        }

        // Edit / commit path.
        if (ActiveContext.IsSelectionLocked)
        {
            // Defensive no-op — button should be disabled in this state.
            return;
        }

        if (_tailEditModeActive)
        {
            CommitTailEdit();
        }
        else
        {
            EnterEditMode();
        }
    }

    private void TailDropdown_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressTailSelectionChanged) return;

        if (IsSelectionLocked)
        {
            if (_currentTailEntry is not null && tailDropdown.DataSource is List<TailEntry> lockedList)
            {
                int currentIdx = lockedList.FindIndex(t =>
                    string.Equals(t.Tail, _currentTailEntry.Tail, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.Serial, _currentTailEntry.Serial, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.Ip, _currentTailEntry.Ip, StringComparison.OrdinalIgnoreCase));
                if (currentIdx >= 0 && tailDropdown.SelectedIndex != currentIdx)
                {
                    _suppressTailSelectionChanged = true;
                    tailDropdown.SelectedIndex = currentIdx;
                    _suppressTailSelectionChanged = false;
                }
            }
            return;
        }

        var selected = tailDropdown.SelectedItem as TailEntry;
        if (selected != null)
        {
            TrySelectCsvTailEntry(selected, SelectionSource.Dropdown);
            return;
        }

        // 2026-05-11 (v7.0.11): selected is null (SelectedIndex went to -1).
        // Clear the cache slot — there's no CSV row backing this tab anymore.
        _currentTailEntry = null;
        SetActiveTabSelectionKind(TabSelectionKind.Aircraft); // 2026-09-09 (v7.9.2): cleared tab is no longer a Copy selection
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabSelectedCsvEntries.Count)
        {
            _tabSelectedCsvEntries[_activeTabIndex] = null;
        }
        ipBox.Text = string.Empty;
        _currentTargetIp = null;
        ActiveContext.ClearTail();
        pingTimeLabel.Text = string.Empty;
        SetActionState(ActionState.Ping);
        actionButton.Enabled = true;
        UpdateQuickLinkButtons(_currentTailEntry is not null);
        UpdateSessionButtons();
        RefreshTabStrip();
    }

    private sealed class TailCopyFilter : IMessageFilter
    {
        private const int WM_RBUTTONDOWN = 0x0204;
        private readonly Form1 _form;

        public TailCopyFilter(Form1 form) => _form = form;

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_RBUTTONDOWN) return false;
            if (!_form.tailDropdown.Visible) return false;

            var screenBounds = _form.tailDropdown.RectangleToScreen(_form.tailDropdown.ClientRectangle);
            if (!screenBounds.Contains(Cursor.Position)) return false;
            if (_form._currentTailEntry is null) return true; // swallow, no-op

            Clipboard.SetText(_form._currentTailEntry.Tail);
            _form.BeginInvoke(() =>
            {
                _form._copyToolTip.Show("Copied!", _form.tailDropdown, 0, -25, 2000);
            });
            return true; // swallow the message
        }
    }

    private void ActionButton_Click(object? sender, EventArgs e)
    {
        switch (_actionState)
        {
            case ActionState.Stop:
                StopPingManually();
                return;
            case ActionState.Disconnect:
                StopSshSession();
                return;
        }

        // 2026-05-08: Read the override-aware entry — during override mode the
        // dropdown is hidden and SelectedItem is stale or null. _currentTailEntry
        // is the synthesized override on Form1 when one is committed.
        var selectedItem = _currentTailEntry;
        if (selectedItem is null)
        {
            _messagingModule.ShowInfo("Tail Required", "Select a tail number first.");
            return;
        }

        if (_actionState == ActionState.Connect)
        {
            if (IsWindowsTail)
            {
                StartRdpFlow();
                return;
            }
            StartSshFlow();
            return;
        }

        StartPing();
    }

    private void UpdateSelectionLock()
    {
        bool enable = !IsSelectionLocked;
        tailDropdown.Enabled = enable;
        searchBox.Enabled = enable;
        searchClearButton.Enabled = enable;
        // 2026-05-08: tailRefreshButton.Enabled is owned by
        // UpdateTailEditButtonState (single source of truth — combines
        // IsSelectionLocked and quick-links-busy with the right mode-aware
        // logic).
        UpdateTailEditButtonState();
    }

    private void SetActionState(ActionState state)
    {
        _actionState = state;
        actionButton.Text = state switch
        {
            ActionState.Ping => "Ping",
            ActionState.Stop => "Stop",
            ActionState.Connect => "Connect",
            ActionState.Disconnect => "Disconnect",
            _ => "Ping"
        };
    }

    private void UpdateSessionButtons()
    {
        // 2026-06-02: skip cleanly if there's no valid active tab — this method
        // is reached from coordinator events during the CloseTab index-swap /
        // form-close window. A valid refresh follows once SwitchTab sets the new
        // active index, so nothing is left stale.
        if (!TryGetActiveContext(out var active))
            return;

        var state = _lastAppState ?? active.CurrentState;

        // Prevent WinForms focus cascade when buttons get disabled.
        if (ActiveControl is Button focused)
        {
            _savedFocusButton = focused;
            ActiveControl = null;
        }
        else if (ActiveControl != null)
        {
            _savedFocusButton = null;
        }

        UpdateAssistantIndicators();

        // Compute pure button state from app state
        var bs = SessionButtonState.Compute(state, active.IsPinging,
            hasValidIp: _currentTargetIp is not null || _currentTailEntry is null,
            isCopyStation: ActiveTabIsCopy,
            isSshOnlyCopy: ActiveTabIsSshOnlyCopy);

        // Apply visibility
        routerButton.Visible = bs.RouterVisible;
        ftpButton.Visible = bs.FtpVisible;
        vncButton.Visible = bs.VncVisible;
        sfcsButton.Visible = bs.SfcsVisible;
        shellButton.Visible = bs.ShellVisible;
        ccsFtpButton.Visible = bs.CcsFtpVisible;
        ccsShellButton.Visible = bs.CcsShellVisible;
        ccsRebootButton.Visible = bs.CcsRebootVisible;
        sfcsRebootButton.Visible = bs.SfcsRebootVisible;
        shutdownButton.Visible = bs.ShutdownVisible;
        rebootButton.Visible = bs.RebootVisible;
        PlaceCopyTabButtons();

        // Apply enabled
        actionButton.Enabled = bs.ActionEnabled;
        routerButton.Enabled = bs.RouterEnabled;
        ftpButton.Enabled = bs.FtpEnabled;
        vncButton.Enabled = bs.VncEnabled;
        sfcsButton.Enabled = bs.SfcsEnabled;
        shellButton.Enabled = bs.ShellEnabled;
        ccsFtpButton.Enabled = bs.CcsFtpEnabled;
        ccsShellButton.Enabled = bs.CcsShellEnabled;
        ccsRebootButton.Enabled = bs.CcsRebootEnabled;
        sfcsRebootButton.Enabled = bs.SfcsRebootEnabled;
        shutdownButton.Enabled = bs.ShutdownEnabled;
        rebootButton.Enabled = bs.RebootEnabled;

        // Apply action button mode
        SetActionState(bs.ActionMode switch
        {
            ActionButtonMode.Stop => ActionState.Stop,
            ActionButtonMode.Connect => ActionState.Connect,
            ActionButtonMode.Disconnect => ActionState.Disconnect,
            _ => ActionState.Ping
        });

        UpdateSelectionLock();
        // Phase-aware ipBox lock — see Form1.IpOverride.cs.
        UpdateIpBoxReadOnly();
        ApplyMainLayout(ShouldUseCompactMainLayout());
        RestoreSavedFocusIfMainWindowIsActive();
    }

    private void RestoreSavedFocusIfMainWindowIsActive()
    {
        if (_savedFocusButton is null)
        {
            return;
        }

        if (Form.ActiveForm != this && !ContainsFocus)
        {
            return;
        }

        if (!_savedFocusButton.Enabled || !_savedFocusButton.Visible || !_savedFocusButton.CanFocus)
        {
            // Keep the original target while it is temporarily unavailable. A
            // later refresh restores it unless the user moves focus first.
            return;
        }

        if (_savedFocusButton.Focus())
        {
            _savedFocusButton = null;
        }
    }

    private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
    {
        // Minimize to tray: just hide silently, keep everything running
        if (!_isExiting && !_exitingFromTray && e.CloseReason == CloseReason.UserClosing && _minimizeToTray)
        {
            e.Cancel = true;
            _trayManager.HideToTray();
            return;
        }

        // Actually closing — confirm if any tab has an active connection
        bool anyActive = _contexts.Any(c =>
            c.CurrentState.SshConnected || c.IsPinging || c.IsConnecting);
        if (anyActive && !_isExiting)
        {
            if (!_messagingModule.Confirm(
                "Close Application",
                "You are currently connected.\n\n" +
                "Yes = close anyway\n" +
                "No = leave open"))
            {
                _exitingFromTray = false;
                e.Cancel = true;
                return;
            }
        }

        _isExiting = true;
        StopWorkingAnimation();
        PersistMainCredentials();
        PersistCcsCredentials();
        PersistRdpCredentials();
        PersistVncPassword();
        SaveSettings(); // SaveSettings has internal try/catch — no outer wrap needed

        _appLifetimeCts.Cancel();
        // The source itself is disposed by Form1.Dispose after this closing
        // sequence has torn down every token consumer.
        DisposeOwnedResources(cleanupTempArtifacts: true);

        // Drain pending log records and dispose writer threads. Must be last
        // — anything that logs after this point silently no-ops (writers are
        // disposed, records are dropped). Any module that still wants to log
        // on its own Dispose path must be ordered above this line.
        NetLog.Shutdown();
    }

    private void DisposeOwnedResources(bool cleanupTempArtifacts)
    {
        if (_ownedResourcesDisposed)
        {
            return;
        }

        if (_tailCopyFilter is not null)
        {
            Application.RemoveMessageFilter(_tailCopyFilter);
            _tailCopyFilter = null;
        }

        DisposeNativeShellWindows();
        if (_activeTabIndex >= 0 && _activeTabIndex < _contexts.Count)
            UnsubscribeActive(ActiveContext);
        foreach (var ctx in _contexts)
        {
            UnsubscribeGlobal(ctx);
            ctx.Dispose();
        }
        _contexts.Clear();

        if (cleanupTempArtifacts)
        {
            _startupModule.Cleanup();
        }
        _startupModule.Dispose();
        _csvRefreshService?.Dispose(); // poll dies only on real exit, never on tray-hide
        _trayManager.Dispose();
        _quickLinksModule?.Dispose();
        _fleetTrackerController?.Dispose();
        _copyStationController?.Dispose(); // v7.9.2: stops the Copy monitor + inventory poll, disposes panel/tab once
        _gearMenu?.Dispose();
        _copyStationsPanel?.Dispose(); // v7.10.0
        _qbIcon?.Dispose();
        _apIcon?.Dispose();
        _flightAwareIcon?.Dispose();
        _meridianIcon?.Dispose();
        _copyBeaverIcon?.Dispose();  // v7.11.4
        _copyToolTip?.Dispose();
        _soundModule.Dispose();
        _ownedResourcesDisposed = true;
    }

    private void Form1_Shown(object? sender, EventArgs e)
    {
        var stored = CredentialStore.LoadMain();
        if (stored.HasValue)
        {
            usernameBox.Text = stored.Value.Username;
            passwordBox.Text = stored.Value.Password;
        }

        var ccsStored = CredentialStore.LoadCcs();
        if (ccsStored.HasValue)
        {
            ccsUsernameBox.Text = ccsStored.Value.Username;
            ccsPasswordBox.Text = ccsStored.Value.Password;
        }

        var rdpStored = CredentialStore.LoadRdp();
        if (rdpStored.HasValue)
        {
            rdpUsernameBox.Text = rdpStored.Value.Username;
            rdpPasswordBox.Text = rdpStored.Value.Password;
        }

        _vncPassword = CredentialStore.LoadVncPassword();
        if (_vncPasswordBox != null && !string.IsNullOrEmpty(_vncPassword))
            _vncPasswordBox.Text = _vncPassword;

        // v7.10.0: the Copy-Stations page loads its own stored values at startup,
        // so a Copy tab can connect before the page has ever been opened.
        LoadCopyStationsUi();

        _clientAreaResizeEnabled = true;
        BeginInvoke(ApplyDpiChangedLayout);

        // 2026-05-11 (v7.0.16): chime-preload failures from app startup
        // bubble up here so the user sees a single dialog after the form
        // is fully laid out and credentials are populated. Persisted
        // paths in SettingsData are not touched on failure — next launch
        // retries and warns again if still broken.
        if (_chimeStartupFailures.Count > 0)
        {
            var lines = _chimeStartupFailures
                .Select(f => $"  {f.SlotName} chime: {f.Path}\n    ({f.Error})");
            var body =
                "Custom chime files could not be loaded. Using default Windows sounds " +
                "for this session.\n\n" +
                string.Join("\n\n", lines) +
                "\n\nYou can fix the paths in Settings.";
            _messagingModule.ShowInfo("Chime preload", body);
            _chimeStartupFailures.Clear();
        }
    }

    private bool RequireTailSelected([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TailEntry? selected, bool includeCurrent = false)
    {
        selected = includeCurrent
            ? (_currentTailEntry ?? tailDropdown.SelectedItem as TailEntry)
            : (tailDropdown.SelectedItem as TailEntry);
        if (selected is not null) return true;
        _messagingModule.ShowInfo("Tail Required", "Select a tail number first.");
        return false;
    }

    private bool RequireConnection(string operation)
    {
        if (ActiveContext.CurrentState.SshConnected) return true;
        _messagingModule.ShowInfo("Connection Required", $"Start a connection first (Ping -> Connect) before {operation}.");
        return false;
    }

    private bool TryReloadTails(bool silent, TailReloadMode mode,
        List<TailEntry>? preloaded = null)
    {
        string filter = searchBox.Text;
        try
        {
            // AutoRefresh hands in a list already parsed OFF the UI thread by
            // CsvRefreshService (spec §3.1 step 4); every other mode parses here.
            var fresh = preloaded ?? TailEntry.LoadFromCsv(AppPaths.CsvPath);
            _allEntries.Clear();
            _allEntries.AddRange(fresh);
            PublishFleetInventorySnapshot();

            EnableUi();
            // AutoRefresh must repaint while a live session holds the selection
            // lock — RefreshTailDropdown early-returns at the IsSelectionLocked
            // guard otherwise (review C2). Its exact (Tail,Ip) reselect is
            // suppressed + connection-neutral, and updateButtons re-disables
            // the dropdown afterward, so a locked tab stays non-interactable.
            RefreshTailDropdown(filter,
                forceWhenLocked: AutoRefreshGates.ForceDropdownRebuild(mode));

            // Order matters: the index/Tail guards must run BEFORE ActiveContext is
            // touched (it throws when no tab is active). The policy reproduces the
            // old mode==Manual condition exactly and adds AutoRefresh-when-unprotected.
            if (_activeTabIndex >= 0
                && ActiveContext.Tail is not null
                && AutoRefreshGates.RunActiveTabReResolution(mode, ActiveContext.Phase))
            {
                // 2026-05-08: Skip CSV-row re-resolution when this tab's
                // identity is user-supplied. The override stays bound to the
                // synthesized entry on Form1 + the primitives on the context;
                // CSV refresh has nothing to apply.
                if (ActiveContext.HasManualTailOverride)
                {
                    return true;
                }

                // 2026-05-11 (v7.0.11): sentinel-cached tab preservation.
                // If the active tab has a cached sentinel CSV row and the
                // refreshed CSV no longer contains that exact (Tail, Ip)
                // row, preserve cache + context. Cache represents user
                // intent — a transient CSV drop shouldn't punish that.
                // Also covers smoke case 4: CSV refresh doesn't replace
                // cached `29972` with the first SN-Orphan row.
                var cachedSentinel = _activeTabIndex < _tabSelectedCsvEntries.Count
                    ? _tabSelectedCsvEntries[_activeTabIndex] : null;
                if (cachedSentinel != null && TailEntry.TailIsSentinel(cachedSentinel.Tail))
                {
                    var refreshedExact = _allEntries.FirstOrDefault(e =>
                        string.Equals(e.Tail, cachedSentinel.Tail, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(e.Ip, cachedSentinel.Ip, StringComparison.OrdinalIgnoreCase));
                    if (refreshedExact == null)
                    {
                        // CSV row gone. Preserve cache + context, skip refresh.
                        return true;
                    }
                    // Row still present — update cache to the refreshed entry
                    // (AssetId may have changed) and skip the SelectTail re-apply
                    // since Tail and Ip are unchanged.
                    _tabSelectedCsvEntries[_activeTabIndex] = refreshedExact;
                    return true;
                }

                // 2026-05-11 (v7.0.7): use the shared resolver so a refreshed
                // CSV with multiple sentinel rows picks the one whose IP
                // matches the active context (not just the first). For
                // non-sentinel tabs (the typical case here now), tail-only
                // fallback is safe — non-sentinel tails are unique.
                var freshEntry = ResolveContextCsvEntry(ActiveContext);
                if (freshEntry is null)
                {
                    ActiveContext.ClearTail();
                }
                else
                {
                    int collidingTab = FindTabByTargetIp(freshEntry.Ip);
                    if (collidingTab >= 0)
                    {
                        // Manual ↻ keeps the v6.8 switch-to-existing-tab behavior; the
                        // silent poll must never steal focus (review M3) — it leaves the
                        // active tab untouched (re-resolving in place would put two tabs
                        // on one IP) and lets the user act when they notice.
                        if (AutoRefreshGates.AllowCollisionSwitchTab(mode))
                        {
                            SwitchTab(collidingTab);
                        }
                        return true;
                    }

                    ActiveContext.SelectTail(
                        ActiveContext.Tail,
                        freshEntry.Ip,
                        !freshEntry.IsSnSerial);
                }

                _currentTargetIp = ActiveContext.TargetIp;
                ipBox.Text = _currentTargetIp ?? string.Empty;
                UpdateIpBoxReadOnly();
                UpdateTailEditButtonState();   // 2026-05-08
                RefreshTabStrip();
            }

            return true;
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                _messagingModule.ShowError("Missing CSV", $"Could not load aircraft_ip_report.csv: {ex.Message}");
            }
            return false;
        }
    }

    private static string ResolveAppTitle()
    {
        try
        {
            var path = Environment.ProcessPath ?? Application.ExecutablePath;
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.ProductVersion ?? info.FileVersion;
            if (!string.IsNullOrWhiteSpace(version))
            {
                return $"The Connector v{version}";
            }
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to read app version", ex);
        }

        return "The Connector";
    }


    private void Form1_Resize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized && !_isExiting && _minimizeToTray)
        {
            _trayManager.HideToTray();
        }
    }

}
