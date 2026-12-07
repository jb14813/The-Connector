using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace TheConnectorApp.Services;

internal sealed class AssistantManager : IAssistantManager
{
    private readonly SynchronizationContext? _syncCtx;
    private readonly object _lifecycleGate = new();
    private readonly object _environmentGate = new();
    private readonly Func<Task>? _ensureEnvironmentOverride;
    private readonly string _dataRoot;
    private readonly string _configRoot;
    private readonly string _bundledConfigRoot;
    private CoreWebView2Environment? _environment;
    private Task? _environmentTask;
    private AppConfig _endpoints = new();
    private AssetPandaConfig _assetConfig = new();
    private QuickbaseSession? _qbSession;
    private AssetPandaSession? _apSession;
    private string _qbUser = string.Empty;
    private string _qbPass = string.Empty;
    private string _apUser = string.Empty;
    private string _apPass = string.Empty;
    private volatile bool _disposed;
    private bool _qbInitialAuthDone;
    private bool _apInitialAuthDone;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    // Sticky after the first successful authentication so transient hidden-
    // session state does not disable a link or flash its status dot red. The
    // next click repairs the session if needed.
    public bool QuickbaseButtonsEnabled => HasQuickbaseCreds && _qbInitialAuthDone;
    public bool AssetPandaButtonsEnabled => HasAssetCreds && _apInitialAuthDone;
    public bool HasQuickbaseCreds => !string.IsNullOrWhiteSpace(_qbUser) && !string.IsNullOrWhiteSpace(_qbPass);
    public bool HasAssetCreds => !string.IsNullOrWhiteSpace(_apUser) && !string.IsNullOrWhiteSpace(_apPass);
    public event Action? SessionStateChanged;

    public AssistantManager(SynchronizationContext? syncCtx)
    {
        _syncCtx = syncCtx;
        _dataRoot = Path.Combine(AppPaths.LocalDataRoot, "assistant");
        _configRoot = Path.Combine(_dataRoot, "config");
        _bundledConfigRoot = Path.Combine(AppContext.BaseDirectory, "Config");
    }

    internal AssistantManager(SynchronizationContext? syncCtx, Func<Task> ensureEnvironmentAsync)
        : this(syncCtx)
    {
        _ensureEnvironmentOverride = ensureEnvironmentAsync ??
            throw new ArgumentNullException(nameof(ensureEnvironmentAsync));
    }

    public void UpdateCredentials(string qbUser, string qbPass, string apUser, string apPass)
    {
        // Null-coalesce before comparison to avoid spurious change detection
        // when null is passed repeatedly (null != string.Empty → false positive)
        var effectiveQbUser = qbUser ?? string.Empty;
        var effectiveQbPass = qbPass ?? string.Empty;
        var effectiveApUser = apUser ?? string.Empty;
        var effectiveApPass = apPass ?? string.Empty;

        var qbChanged = !string.Equals(_qbUser, effectiveQbUser, StringComparison.Ordinal) || !string.Equals(_qbPass, effectiveQbPass, StringComparison.Ordinal);
        var apChanged = !string.Equals(_apUser, effectiveApUser, StringComparison.Ordinal) || !string.Equals(_apPass, effectiveApPass, StringComparison.Ordinal);
        AssistantLogger.Info($"UpdateCredentials qbChanged={qbChanged} apChanged={apChanged} hasQbCreds={!string.IsNullOrWhiteSpace(qbUser)} hasApCreds={!string.IsNullOrWhiteSpace(apUser)}");

        _qbUser = effectiveQbUser;
        _qbPass = effectiveQbPass;
        _apUser = effectiveApUser;
        _apPass = effectiveApPass;
        if (qbChanged)
        {
            _qbInitialAuthDone = false;
            _qbSession?.Reset();
            _qbSession?.SetCredentials(_qbUser, _qbPass);
        }
        if (apChanged)
        {
            _apInitialAuthDone = false;
            _apSession?.Reset();
            _apSession?.SetCredentials(_apUser, _apPass);
        }
    }

    public async Task InitializeAsync()
    {
        if (_disposed) return;
        await EnsureEnvironmentAsync();
        if (_disposed) return;
        LoadConfigs();
        EnsureSessionInstances();
        if (_disposed) return;
        AssistantLogger.Info("Assistant initialized");
    }

    public async Task EnsureSessionsAsync()
    {
        if (_disposed) return;
        await EnsureEnvironmentAsync();
        if (_disposed) return;
        EnsureSessionInstances();
        if (_disposed) return;
        if (!TryGetSessions(out var qbSession, out var apSession)) return;
        var environment = GetEnvironment();

        async Task WarmQbAsync()
        {
            try
            {
                AssistantLogger.Info("Quickbase warmup start");
                await qbSession!.EnsureSessionAsync(environment!, force: true);
                if (_disposed) return;
                if (qbSession.IsReady) _qbInitialAuthDone = true;
                // Log the live warm-up result honestly even though the sticky
                // ready-to-click state can remain enabled for a repair click.
                if (qbSession.IsReady)
                    AssistantLogger.Info("Quickbase session established");
                else
                    AssistantLogger.Warn("Quickbase warmup did not establish a healthy session");
            }
            catch (Exception ex)
            {
                if (_disposed) return;
                _qbInitialAuthDone = false;
                qbSession!.IsReady = false;
                AssistantLogger.Error("Quickbase session warmup failed", ex);
            }
            RaiseSessionStateChanged();
        }

        async Task WarmApAsync()
        {
            try
            {
                AssistantLogger.Info("AssetPanda warmup start");
                await apSession!.EnsureSessionAsync(environment!, force: true);
                if (_disposed) return;
                if (apSession.IsReady) _apInitialAuthDone = true;
                // Same live-result logging as Quickbase above.
                if (apSession.IsReady)
                    AssistantLogger.Info("AssetPanda session established");
                else
                    AssistantLogger.Warn("AssetPanda warmup did not establish a healthy session");
            }
            catch (Exception ex)
            {
                if (_disposed) return;
                _apInitialAuthDone = false;
                apSession!.IsReady = false;
                AssistantLogger.Error("AssetPanda session warmup failed", ex);
            }
            RaiseSessionStateChanged();
        }

        var qbTask = HasQuickbaseCreds && environment is not null ? WarmQbAsync() : Task.CompletedTask;
        var apTask = HasAssetCreds && environment is not null ? WarmApAsync() : Task.CompletedTask;
        await Task.WhenAll(qbTask, apTask);
    }

    public async Task OpenQuickbaseAsync(string tableKey, string tail)
    {
        if (_disposed) return;
        await EnsureEnvironmentAsync();
        if (_disposed) return;
        EnsureSessionInstances();
        if (_disposed) return;
        if (!TryGetSessions(out var qbSession, out _)) return;
        var environment = GetEnvironment();
        if (environment is null) return;
        if (!HasQuickbaseCreds)
        {
            throw new InvalidOperationException("Quickbase credentials are required.");
        }

        var table = qbSession!.ResolveTable(tableKey);
        if (table is null)
        {
            throw new InvalidOperationException($"Unknown table '{tableKey}'.");
        }

        AssistantLogger.Info($"Opening Quickbase table={tableKey} tail={tail}");
        try
        {
            await qbSession.EnsureSessionAsync(environment, force: qbSession.CredsChanged);
            if (_disposed) return;
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            AssistantLogger.Error("Quickbase browser session failed", ex);
            RaiseSessionStateChanged();
            throw;
        }
        RaiseSessionStateChanged();

        string url = qbSession.BuildQuickbaseUrl(table, tail);
        var cookies = await qbSession.CollectCookiesAsync();
        if (_disposed) return;
        if (!qbSession.IsReady)
        {
            AssistantLogger.Warn("Quickbase session not ready — opening visible window for manual login");
        }
        await RunOnUiAsync(() => AssistantWebViewForm.ShowAsync(environment, url, cookies, tail));
    }

    public async Task OpenAssetPandaAsync(string tail, bool assetItems = false)
    {
        if (_disposed) return;
        if (!HasAssetCreds) throw new InvalidOperationException("AssetPanda credentials are required.");
        // Mirror the Opening-log line OpenQuickbaseAsync emits so the app log
        // shows the click intent before any hidden session repair work runs.
        AssistantLogger.Info($"Opening AssetPanda tail={tail}");
        await EnsureEnvironmentAsync();
        if (_disposed) return;
        EnsureSessionInstances();
        if (_disposed) return;
        if (!TryGetSessions(out _, out var apSession)) return;
        var environment = GetEnvironment();
        if (environment is null) return;

        var targetUrl = apSession!.GetAssetSearchUrl(tail, assetItems);
        var ready = await PrepareAssetPandaLaunchAsync(apSession, environment);
        if (_disposed) return;
        RaiseSessionStateChanged();
        if (!ready)
        {
            AssistantLogger.Warn("AssetPanda launch skipped because the fresh login did not establish a session");
            return;
        }

        var cookies = await apSession.CollectCookiesAsync();
        if (_disposed) return;
        // v7.12.0: its own private profile, so no earlier window's Asset Panda
        // session (and remembered search) carries into this one.
        var profile = AssistantViewerProfile.For(AssistantViewerSite.AssetPanda);
        await RunOnUiAsync(() => AssistantWebViewForm.ShowAsync(environment, targetUrl, cookies, profile: profile));
    }

    private async Task<bool> PrepareAssetPandaLaunchAsync(
        AssetPandaSession session,
        CoreWebView2Environment environment)
    {
        try
        {
            // v7.12.2: start every launch like the first one after app start:
            // clear Asset Panda's cookies and run the same forced login, so the
            // window opens on a brand-new session that honours its search URL.
            // v7.12.3: that login verifies the session by loading a signed-in
            // page, so the post-login pause and the target pre-check that used
            // to follow it only added about three seconds per click.
            var previous = await session.ClearCookiesForFreshLoginAsync();
            await session.EnsureSessionAsync(environment, force: true);
            if (_disposed) return false;
            if (!session.IsReady)
            {
                AssistantLogger.Warn("AssetPanda automatic login did not establish a session");
                return false;
            }

            // 2026-10-07 (v8.1.1): confirm the login really replaced the
            // session. A late response from the previous page can set the old
            // session cookie back after the clear; the login then verifies
            // against that old session and the window would open on its
            // remembered search. One more clear and login covers that.
            var current = await session.GetSessionFingerprintAsync();
            if (_disposed) return false;
            if (AssetPandaSession.FreshLoginKeptPreviousSession(previous, current))
            {
                AssistantLogger.Warn("AssetPanda fresh login kept the previous session; clearing and logging in once more");
                previous = await session.ClearCookiesForFreshLoginAsync();
                session.IsReady = false;
                await session.EnsureSessionAsync(environment, force: true);
                if (_disposed) return false;
                if (!session.IsReady)
                {
                    AssistantLogger.Warn("AssetPanda retried login did not establish a session");
                    return false;
                }
                current = await session.GetSessionFingerprintAsync();
                if (_disposed) return false;
                if (AssetPandaSession.FreshLoginKeptPreviousSession(previous, current))
                {
                    // Open anyway: a stale search beats no window, and the log
                    // line shows what happened.
                    AssistantLogger.Warn("AssetPanda retried login still kept the previous session; the window may show its last search");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            if (_disposed) return false;
            AssistantLogger.Error("AssetPanda browser session failed", ex);
            session.IsReady = false;
            return false;
        }
    }

    public async Task OpenFlightAwareAsync(string tail)
    {
        if (_disposed) return;
        var trimmed = (tail ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Tail number is required.", nameof(tail));
        }

        await EnsureEnvironmentAsync();
        if (_disposed) return;
        var environment = GetEnvironment();
        if (environment is null) return;
        var normalizedTail = trimmed.ToUpperInvariant();
        var url = $"https://www.flightaware.com/live/flight/{Uri.EscapeDataString(normalizedTail)}";
        AssistantLogger.Info($"Opening FlightAware tail={normalizedTail}");
        var adCleanScript = BuildFlightAwareAdBlockScript();
        await RunOnUiAsync(() => AssistantWebViewForm.ShowAsync(environment, url, new List<CookiePayload>(), null, adCleanScript));
    }

    internal static string BuildFlightAwareAdBlockScript()
    {
        var css = @"
(function() {
    try {
        const style = document.createElement('style');
        style.id = 'fa-adclean';
        style.textContent = `
            iframe[src*='ads'], iframe[src*='doubleclick'], iframe[src*='googlesyndication'], iframe[src*='adservice'] { display:none !important; }
            [class*='ad-'], [class*='ad_'], [class*='ad '], [class$=' ad'], [id*='ad-'], [id*='ad_'], [id*='ad '], [id$=' ad'],
            .ad, .ads, .adslot, .ad-slot, .ad-container, .advert, .advertisement, .banner-ad, .sponsor, [id*='sponsor'], [class*='sponsor'],
            #leaderboard, #banner, #top-banner, #bottom-banner, #header-ads, #footer-ads, [data-testid*='ad'], [aria-label*='ad'] {
                display: none !important;
            }
        `;
        document.documentElement.appendChild(style);
    } catch (_) { /* ignore */ }
})();";
        return WebViewSessionBase.BuildOriginGuardedScript(css, ["flightaware.com"]);
    }

    private Task RunOnUiAsync(Func<Task> action)
    {
        if (_disposed)
            return Task.CompletedTask;

        if (_syncCtx == null)
            return action();

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _syncCtx.Post(_ =>
        {
            if (_disposed)
            {
                tcs.TrySetResult();
                return;
            }

            try
            {
                action().ContinueWith(t =>
                {
                    if (t.IsFaulted) tcs.TrySetException(t.Exception!.InnerExceptions);
                    else if (t.IsCanceled) tcs.TrySetCanceled();
                    else tcs.TrySetResult();
                }, TaskScheduler.Default);
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, null);
        return tcs.Task;
    }

    internal Task RunOnUiAsyncForTest(Func<Task> action) => RunOnUiAsync(action);

    private async Task EnsureEnvironmentAsync()
    {
        if (_disposed) return;
        if (_ensureEnvironmentOverride is not null)
        {
            await _ensureEnvironmentOverride();
            return;
        }

        Task envTask;
        lock (_environmentGate)
        {
            if (_environment != null)
            {
                return;
            }

            _environmentTask ??= CreateEnvironmentCoreAsync();
            envTask = _environmentTask;
        }

        await envTask;
    }

    private async Task CreateEnvironmentCoreAsync()
    {
        try
        {
            Directory.CreateDirectory(_dataRoot);
            var profilePath = Path.Combine(_dataRoot, "wv2-profile");
            try { if (Directory.Exists(profilePath)) Directory.Delete(profilePath, recursive: true); }
            catch (Exception ex) { AssistantLogger.Error("Failed to clear WebView2 profile", ex); }
            var environment = await CoreWebView2Environment.CreateAsync(null, profilePath);
            lock (_environmentGate)
            {
                if (!_disposed)
                {
                    _environment = environment;
                }
            }
        }
        catch
        {
            lock (_environmentGate)
            {
                _environmentTask = null;
            }

            throw;
        }
    }

    private void LoadConfigs()
    {
        EnsureConfigFiles();
        AppConfig? bundledDefaults = null;
        _endpoints = new AppConfig();
        try
        {
            var bundledQuickbasePath = Path.Combine(_bundledConfigRoot, "quickbase.json");
            if (File.Exists(bundledQuickbasePath))
            {
                bundledDefaults = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(bundledQuickbasePath), JsonOpts);
                _endpoints = bundledDefaults ?? new AppConfig();
            }
        }
        catch (Exception ex) { AssistantLogger.Error("Failed to load bundled quickbase.json", ex); }

        try
        {
            var quickbasePath = Path.Combine(_configRoot, "quickbase.json");
            if (File.Exists(quickbasePath))
            {
                var loaded = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(quickbasePath), JsonOpts);
                if (loaded is not null)
                {
                    // Start from bundled defaults and overlay user endpoints/tables when provided.
                    if (bundledDefaults is not null)
                    {
                        _endpoints = MergeQuickbaseConfigs(bundledDefaults, loaded);
                    }
                    else
                    {
                        _endpoints = loaded;
                    }
                }
            }
        }
        catch (Exception ex) { AssistantLogger.Error("Failed to load user quickbase.json", ex); }

        if (bundledDefaults is not null)
        {
            foreach (var table in _endpoints.Tables)
            {
                var match = bundledDefaults.Tables.FirstOrDefault(t => t.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    if ((!table.FilterFieldId.HasValue || table.FilterFieldId <= 0) && match.FilterFieldId.HasValue && match.FilterFieldId > 0)
                    {
                        table.FilterFieldId = match.FilterFieldId;
                    }
                    if (string.IsNullOrWhiteSpace(table.FilterOp) && !string.IsNullOrWhiteSpace(match.FilterOp))
                    {
                        table.FilterOp = match.FilterOp;
                    }
                }
            }
        }

        try
        {
            var assetPath = Path.Combine(_configRoot, "assetpanda.json");
            if (File.Exists(assetPath))
            {
                _assetConfig = JsonSerializer.Deserialize<AssetPandaConfig>(File.ReadAllText(assetPath), JsonOpts) ?? new AssetPandaConfig();
            }
        }
        catch (Exception ex) { AssistantLogger.Error("Failed to load assetpanda.json", ex); _assetConfig = new AssetPandaConfig(); }
    }

    internal static AppConfig MergeQuickbaseConfigs(AppConfig bundledDefaults, AppConfig loaded)
    {
        var merged = new AppConfig
        {
            QuickbaseRealm = string.IsNullOrWhiteSpace(loaded.QuickbaseRealm) ? bundledDefaults.QuickbaseRealm : loaded.QuickbaseRealm,
            LoginPath = string.IsNullOrWhiteSpace(loaded.LoginPath) ? bundledDefaults.LoginPath : loaded.LoginPath,
            Tables = new List<TableConfig>(bundledDefaults.Tables)
        };

        foreach (var table in loaded.Tables)
        {
            var existing = merged.Tables.FirstOrDefault(t => t.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                merged.Tables.Add(table);
            }
            else
            {
                // Overlay fields from user config.
                existing.DBID = string.IsNullOrWhiteSpace(table.DBID) ? existing.DBID : table.DBID;
                existing.ReportID = string.IsNullOrWhiteSpace(table.ReportID) ? existing.ReportID : table.ReportID;
                existing.FilterFieldId = table.FilterFieldId ?? existing.FilterFieldId;
                existing.FilterOp = string.IsNullOrWhiteSpace(table.FilterOp) ? existing.FilterOp : table.FilterOp;
            }
        }

        return merged;
    }

    private void EnsureSessionInstances()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;

            if (_qbSession == null)
            {
                _qbSession = new QuickbaseSession(_syncCtx, _dataRoot, _endpoints);
                _qbSession.SetCredentials(_qbUser, _qbPass);
            }
            if (_apSession == null)
            {
                _apSession = new AssetPandaSession(_syncCtx, _dataRoot, _assetConfig);
                _apSession.SetCredentials(_apUser, _apPass);
            }
        }
    }

    private bool TryGetSessions(
        out QuickbaseSession? qbSession,
        out AssetPandaSession? apSession)
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                qbSession = null;
                apSession = null;
                return false;
            }

            qbSession = _qbSession;
            apSession = _apSession;
            return qbSession is not null && apSession is not null;
        }
    }

    private CoreWebView2Environment? GetEnvironment()
    {
        lock (_environmentGate)
        {
            return _disposed ? null : _environment;
        }
    }

    private void RaiseSessionStateChanged()
    {
        try { SessionStateChanged?.Invoke(); }
        catch (ObjectDisposedException) { }
    }

    private void EnsureConfigFiles()
        => ConfigRefresher.Refresh(_bundledConfigRoot, _configRoot);

    public void Dispose()
    {
        QuickbaseSession? qbSession;
        AssetPandaSession? apSession;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            qbSession = _qbSession;
            apSession = _apSession;
            _qbSession = null;
            _apSession = null;
        }

        qbSession?.Dispose();
        apSession?.Dispose();
        lock (_environmentGate)
        {
            _environment = null;
            _environmentTask = null;
        }
    }
}
