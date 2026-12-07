using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace TheConnectorApp.Services;

internal abstract class WebViewSessionBase : IDisposable
{
    private static readonly TimeSpan DefaultProbeTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerifiedSessionCookieTtl = TimeSpan.FromMinutes(15);

    protected readonly SynchronizationContext? SyncCtx;
    protected readonly string DataRoot;
    protected WebView2? WebView;
    private Form? _hiddenHost;
    private readonly object _lifecycleGate = new();
    private volatile bool _disposed;
    private int _lifecycleGeneration;
    private DateTime _lastProbeUtc;
    private readonly SemaphoreSlim _loginGate = new(1, 1);

    // Test-only synchronization seam for the callback-time check/publication race.
    internal Action? BeforeWebViewPublicationForTest { get; set; }

    public bool IsReady { get; internal set; }
    public DateTime? NextCookieExpiryUtc { get; private set; }

    protected virtual TimeSpan ProbeCacheTtl => DefaultProbeTtl;

    protected WebViewSessionBase(SynchronizationContext? syncCtx, string dataRoot)
    {
        SyncCtx = syncCtx;
        DataRoot = dataRoot;
    }

    private int CaptureLifecycleGeneration() => Volatile.Read(ref _lifecycleGeneration);

    private bool IsCurrentLifecycle(int generation) =>
        !_disposed && CaptureLifecycleGeneration() == generation;

    private bool TryPublishLifecycle(int generation, Action publish)
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _lifecycleGeneration != generation) return false;
            publish();
            return true;
        }
    }

    private bool TryReadLifecycleState(
        int generation,
        out DateTime lastProbeUtc,
        out DateTime? cookieExpiryUtc)
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _lifecycleGeneration != generation)
            {
                lastProbeUtc = default;
                cookieExpiryUtc = null;
                return false;
            }

            lastProbeUtc = _lastProbeUtc;
            cookieExpiryUtc = NextCookieExpiryUtc;
            return true;
        }
    }

    protected Task RunOnUiAsync(Func<Task> action) =>
        RunOnUiAsync(CaptureLifecycleGeneration(), action);

    private Task RunOnUiAsync(int generation, Func<Task> action)
    {
        if (!IsCurrentLifecycle(generation))
            return Task.CompletedTask;

        if (SyncCtx == null)
            return action();

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SyncCtx.Post(_ =>
        {
            if (_disposed || Volatile.Read(ref _lifecycleGeneration) != generation)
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

    // ── Abstract members ──────────────────────────────────────────

    protected abstract Uri GetLoginUri();
    protected abstract string BuildLoginScript();

    /// <summary>
    /// Returns the set of allowed host suffixes for credential injection.
    /// If the login URI's host does not end with one of these suffixes,
    /// credentials will NOT be injected (prevents config-driven phishing).
    /// Returning null or an empty list disables credential injection.
    /// </summary>
    protected virtual IReadOnlyList<string>? GetAllowedDomains() => null;

    /// <summary>
    /// Checks whether a host matches one of the allowed domain suffixes.
    /// Exact match or subdomain match (host ends with ".domain").
    /// </summary>
    internal static bool IsHostAllowed(string host, IReadOnlyList<string> allowedDomains)
    {
        foreach (var domain in allowedDomains)
        {
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The cookies a private viewer window is seeded with: every cookie whose
    /// domain is one of <paramref name="allowedDomains"/> or a subdomain of one
    /// (a leading dot is ignored). Nothing when no domains are allowed.
    /// </summary>
    internal static List<CookiePayload> SelectCookiesForDomains(
        IEnumerable<CookiePayload> cookies,
        IReadOnlyList<string>? allowedDomains)
    {
        if (allowedDomains is not { Count: > 0 }) return new();
        return cookies
            .Where(cookie => !string.IsNullOrWhiteSpace(cookie.Domain)
                && IsHostAllowed(cookie.Domain.TrimStart('.'), allowedDomains))
            .ToList();
    }

    /// <summary>
    /// Every cookie in the shared profile that belongs to this site's allowed
    /// domains, for seeding a private viewer window (v7.12.0).
    /// </summary>
    protected async Task<List<CookiePayload>> CollectCookiesForAllowedDomainsAsync()
    {
        if (WebView?.CoreWebView2 == null) return new();
        // An empty URI returns every cookie in the profile.
        var all = await WebView.CoreWebView2.CookieManager.GetCookiesAsync(string.Empty);
        return SelectCookiesForDomains(
            all.Select(cookie => CookiePayload.FromCoreWebView2Cookie(cookie, string.Empty)),
            GetAllowedDomains());
    }

    /// <summary>
    /// Final credential-injection gate. The configured login URL is checked
    /// before navigation, but redirects may land on a different page. Only an
    /// HTTPS page whose final host is still allowlisted may receive the login
    /// script.
    /// </summary>
    internal static bool IsCredentialInjectionTargetAllowed(
        Uri? currentUri,
        IReadOnlyList<string>? allowedDomains)
    {
        if (currentUri is null
            || !currentUri.IsAbsoluteUri
            || !currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return allowedDomains is { Count: > 0 }
            && IsHostAllowed(currentUri.Host, allowedDomains);
    }

    protected abstract Task<bool> IsLoggedInAsync();
    protected abstract Task<bool> ProbeSessionAsync();
    protected abstract Task<DateTime?> GetEarliestCookieExpiryAsync();
    public abstract Task<List<CookiePayload>> CollectCookiesAsync();

    // ── Concrete: WebView lifecycle ───────────────────────────────

    private async Task EnsureWebViewAsync(CoreWebView2Environment env, int generation)
    {
        if (!IsCurrentLifecycle(generation)) return;
        // Bind queued UI work to the caller's generation. A credential reset may
        // happen after admission but before this callback runs.
        await RunOnUiAsync(generation, async () =>
        {
            if (!IsCurrentLifecycle(generation)) return;
            BeforeWebViewPublicationForTest?.Invoke();
            WebView2 webView;
            Form hiddenHost;
            lock (_lifecycleGate)
            {
                if (_disposed || _lifecycleGeneration != generation) return;
                if (WebView != null && WebView.CoreWebView2 != null) return;
                WebView ??= new WebView2
                {
                    Visible = false,
                    Size = new System.Drawing.Size(1, 1)
                };

                if (_hiddenHost is null || _hiddenHost.IsDisposed)
                {
                    _hiddenHost = new OffscreenHost();
                }
                webView = WebView;
                hiddenHost = _hiddenHost;
            }

            _ = hiddenHost.Handle;
            hiddenHost.Controls.Add(webView);
            await webView.EnsureCoreWebView2Async(env);
            if (!IsCurrentLifecycle(generation)) return;
            webView.CoreWebView2!.Settings.AreDevToolsEnabled = false;
            webView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            webView.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
            webView.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
            // Keep the hidden credential-bearing WebView on its explicit HTTPS
            // allowlist for its entire lifetime. Installing this before the
            // first login navigation closes the window where a client-side
            // redirect could start between a C# Source check and script
            // execution; the in-script origin guard below remains a second
            // boundary at the exact DOM-mutation point.
            var allowedDomains = GetAllowedDomains();
            webView.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target)
                    && (IsCredentialInjectionTargetAllowed(target, allowedDomains)
                        // The blank parking page loads nothing and never receives
                        // the login script (PerformLoginAsync re-checks the
                        // final page against the allowlist before injecting).
                        || IsParkingPage(target)))
                {
                    return;
                }

                args.Cancel = true;
                var blockedTarget = Uri.TryCreate(args.Uri, UriKind.Absolute, out var blocked)
                    ? $"{blocked.Scheme}://{blocked.Host}"
                    : "(unknown)";
                AssistantLogger.Error(
                    $"{GetType().Name} navigation blocked: target '{blockedTarget}' is not an allowed HTTPS origin");
            };
        });
    }

    // 2026-10-07 (v8.1.2): the page a login leaves in the hidden WebView (the
    // site's landing page) keeps running the site's own scripts for as long
    // as the app sits. Its periodic requests carry the old session cookie,
    // and a response that lands after the next launch's cookie clear sets
    // that cookie back, so the "fresh" login verifies the OLD session and the
    // new window opens on it and shows its first search. Parking the WebView
    // on a blank page unloads that document and its scripts before the clear,
    // so nothing can bring the old session back.
    internal static readonly Uri ParkingPage = new("about:blank");

    /// <summary>True for the blank page the hidden WebView is parked on between logins.</summary>
    internal static bool IsParkingPage(Uri? uri) =>
        uri is not null && uri.IsAbsoluteUri && uri == ParkingPage;

    /// <summary>
    /// Navigates the hidden WebView to the blank parking page and waits for
    /// that navigation to complete (bounded), unloading whatever page the last
    /// login left behind. Nothing to do when the WebView is not created yet.
    /// </summary>
    protected async Task ParkAsync(CancellationToken ct = default)
    {
        var wv = WebView;
        if (wv?.CoreWebView2 == null) return;
        var tracker = new LoginNavigationTracker(ParkingPage);
        void StartingHandler(object? _, CoreWebView2NavigationStartingEventArgs e) =>
            tracker.OnNavigationStarting(e.Uri, e.NavigationId, e.IsRedirected);
        void CompletedHandler(object? _, CoreWebView2NavigationCompletedEventArgs e) =>
            tracker.OnNavigationCompleted(e.NavigationId, e.IsSuccess);
        wv.NavigationStarting += StartingHandler;
        wv.NavigationCompleted += CompletedHandler;
        try
        {
            wv.CoreWebView2.Navigate(ParkingPage.AbsoluteUri);
            // about:blank commits almost at once; the bound only guards a hung WebView.
            var completed = await Task.WhenAny(tracker.Completed, Task.Delay(5000, ct));
            if (completed != tracker.Completed)
            {
                AssistantLogger.Warn($"{GetType().Name} parking navigation did not complete within 5s; continuing");
            }
        }
        finally
        {
            wv.NavigationStarting -= StartingHandler;
            wv.NavigationCompleted -= CompletedHandler;
        }
    }

    // ── Concrete: Session orchestration ───────────────────────────

    public async Task EnsureSessionAsync(CoreWebView2Environment env, bool force, CancellationToken ct = default)
    {
        var generation = CaptureLifecycleGeneration();
        if (!IsCurrentLifecycle(generation)) return;
        await _loginGate.WaitAsync(ct);
        try
        {
            if (!IsCurrentLifecycle(generation)) return;
            await EnsureWebViewAsync(env, generation);
            if (!IsCurrentLifecycle(generation) || WebView?.CoreWebView2 == null) return;

            if (!force)
            {
                if (!TryReadLifecycleState(generation, out var lastProbeUtc, out var cookieExpiryUtc)) return;
                // Fast path: cached expiry says cookies are still valid.
                if (cookieExpiryUtc.HasValue && cookieExpiryUtc.Value > DateTime.UtcNow)
                {
                    var cachedExpiryUtc = cookieExpiryUtc.Value;
                    if (DateTime.UtcNow - lastProbeUtc < ProbeCacheTtl)
                    {
                        if (!TryPublishLifecycle(generation, () => IsReady = true)) return;
                        AssistantLogger.Info($"{GetType().Name} session valid (probe cached, age={(DateTime.UtcNow - lastProbeUtc).TotalSeconds:F0}s).");
                        return;
                    }

                    // Verify the server still recognises the session.
                    var probeSucceeded = await ProbeSessionAsync();
                    if (!IsCurrentLifecycle(generation)) return;
                    if (probeSucceeded)
                    {
                        var now = DateTime.UtcNow;
                        if (!TryPublishLifecycle(generation, () =>
                            {
                                _lastProbeUtc = now;
                                IsReady = true;
                            })) return;
                        AssistantLogger.Info($"{GetType().Name} session valid (cookie expires in {(cachedExpiryUtc - now).TotalMinutes:F0}m).");
                        return;
                    }
                    AssistantLogger.Info($"{GetType().Name} cached cookies expired server-side, re-authenticating.");
                    if (!TryPublishLifecycle(generation, () => NextCookieExpiryUtc = null)) return;
                }

                // Slow path: check actual cookies in the WebView.
                var loggedIn = await IsLoggedInAsync();
                if (!IsCurrentLifecycle(generation)) return;
                if (loggedIn)
                {
                    var expiry = await GetEarliestCookieExpiryAsync();
                    if (!IsCurrentLifecycle(generation)) return;
                    var probeSucceeded = await ProbeSessionAsync();
                    if (!IsCurrentLifecycle(generation)) return;
                    if (probeSucceeded)
                    {
                        var now = DateTime.UtcNow;
                        var verifiedUntil = expiry.HasValue && expiry.Value > now
                            ? expiry.Value
                            : now.Add(VerifiedSessionCookieTtl);
                        if (!TryPublishLifecycle(generation, () =>
                            {
                                _lastProbeUtc = now;
                                NextCookieExpiryUtc = verifiedUntil;
                                IsReady = true;
                            })) return;
                        AssistantLogger.Info($"{GetType().Name} session valid (cookie recheck in {(verifiedUntil - now).TotalMinutes:F0}m).");
                        return;
                    }

                    if (expiry.HasValue && expiry.Value > DateTime.UtcNow)
                    {
                        AssistantLogger.Info($"{GetType().Name} cookies present but expired server-side, re-authenticating.");
                    }
                    else
                    {
                        AssistantLogger.Info($"{GetType().Name} cookies present but not accepted by server, re-authenticating.");
                    }
                }
            }

            await PerformLoginAsync(generation, ct);
        }
        catch (Exception ex) when (
            !(ex is OperationCanceledException && ct.IsCancellationRequested)
            && !IsCurrentLifecycle(generation))
        {
            // Reset/Dispose may close the WebView while one of its cookie,
            // navigation, or script awaits is completing. The obsolete
            // operation owns no state after its generation is invalidated,
            // so teardown-induced faults are intentionally silent. Faults
            // from the current generation still propagate to the caller.
        }
        finally
        {
            _loginGate.Release();
        }
    }

    // ── Login flow ────────────────────────────────────────────────

    private async Task PerformLoginAsync(int generation, CancellationToken ct)
    {
        if (!IsCurrentLifecycle(generation)) return;
        var wv = WebView;
        if (wv?.CoreWebView2 == null) return;

        var loginUri = GetLoginUri();

        // Validate the configured login URI before the first navigation. The
        // lifetime NavigationStarting handler and final execution checks below
        // enforce this same policy across redirects and retries.
        var allowedDomains = GetAllowedDomains();
        if (!IsCredentialInjectionTargetAllowed(loginUri, allowedDomains))
        {
            AssistantLogger.Error(
                $"{GetType().Name} login blocked: target '{loginUri.Scheme}://{loginUri.Host}' is not an allowed HTTPS origin");
            TryPublishLifecycle(generation, () => IsReady = false);
            return;
        }

        AssistantLogger.Info($"{GetType().Name} navigating to login {loginUri}");

        // 2026-10-07 (v8.1.1): the WebView may still be loading the previous
        // page (the landing page after the warmup's or the last launch's
        // login). Starting this navigation cancels that load, and WebView2
        // reports the cancelled one as NavigationCompleted(IsSuccess=false)
        // first. The tracker waits for this navigation's own completion, found
        // by the id WebView2 assigns in NavigationStarting (see its remarks).
        var tracker = new LoginNavigationTracker(loginUri);
        void StartingHandler(object? _, CoreWebView2NavigationStartingEventArgs e) =>
            tracker.OnNavigationStarting(e.Uri, e.NavigationId, e.IsRedirected);
        void CompletedHandler(object? _, CoreWebView2NavigationCompletedEventArgs e) =>
            tracker.OnNavigationCompleted(e.NavigationId, e.IsSuccess);
        wv.NavigationStarting += StartingHandler;
        wv.NavigationCompleted += CompletedHandler;
        try
        {
            // Navigate rather than the Source setter: Navigate always starts a
            // navigation, so the tracker always sees its NavigationStarting.
            wv.CoreWebView2.Navigate(loginUri.AbsoluteUri);
            var completed = await Task.WhenAny(tracker.Completed, Task.Delay(15000, ct));
            if (!IsCurrentLifecycle(generation)) return;
            if (completed != tracker.Completed)
            {
                AssistantLogger.Error($"{GetType().Name} login page navigation timed out (15s)");
                TryPublishLifecycle(generation, () => IsReady = false);
                return;
            }
            // Also check if navigation failed
            var navigationSucceeded = await tracker.Completed.ConfigureAwait(true);
            if (!IsCurrentLifecycle(generation)) return;
            if (!navigationSucceeded)
            {
                AssistantLogger.Error($"{GetType().Name} login page navigation failed");
                TryPublishLifecycle(generation, () => IsReady = false);
                return;
            }
        }
        finally
        {
            wv.NavigationStarting -= StartingHandler;
            wv.NavigationCompleted -= CompletedHandler;
        }

        // NavigationCompleted can follow redirects. Revalidate the final page
        // immediately before constructing/injecting the credential-bearing
        // script so an allowed login endpoint cannot redirect credentials to
        // an HTTP page or an untrusted host.
        if (!IsCredentialInjectionTargetAllowed(wv.Source, allowedDomains))
        {
            var blockedTarget = wv.Source is { IsAbsoluteUri: true } source
                ? $"{source.Scheme}://{source.Host}"
                : "(unknown)";
            AssistantLogger.Error(
                $"{GetType().Name} login blocked after redirect: target '{blockedTarget}' is not an allowed HTTPS origin");
            TryPublishLifecycle(generation, () => IsReady = false);
            return;
        }

        var script = BuildLoginScript();
        if (!string.IsNullOrWhiteSpace(script))
        {
            var submitted = await TrySubmitLoginScriptAsync(
                wv,
                script,
                allowedDomains,
                generation,
                ct);
            if (!IsCurrentLifecycle(generation)) return;
            if (!submitted)
            {
                // 2026-04-26: when the injection script reports submitted=false the
                // form fill never happened — usually because the page is showing a
                // late-rendered SPA form, a CAPTCHA, an interstitial, or a
                // step-up auth screen the script doesn't recognize. Polling for
                // the login cookie is guaranteed to time out (no submit happened),
                // so the previous behavior of falling through to WaitForLoginAsync
                // burned 10 seconds while every UI button stayed disabled inside
                // the busy guard. Fail fast: set IsReady=false and return now.
                // The caller (OpenAssetPandaAsync / OpenQuickbaseAsync) sees
                // IsReady=false and emits its own silent-return Warn line.
                AssistantLogger.Warn($"{GetType().Name} login script did not submit — skipping cookie polling");
                TryPublishLifecycle(generation, () => IsReady = false);
                return;
            }

            {
                // Race NavigationCompleted (traditional form POST) against cookie
                // appearance (AJAX login) — whichever fires first unblocks us.
                using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void NavHandler(object? _, CoreWebView2NavigationCompletedEventArgs e) => navTcs.TrySetResult(e.IsSuccess);
                wv.NavigationCompleted += NavHandler;
                try
                {
                    var cookiePollTask = PollForCookiesAsync(generation, raceCts.Token);
                    var timeoutTask = Task.Delay(10000, raceCts.Token);
                    await Task.WhenAny(navTcs.Task, cookiePollTask, timeoutTask);
                    raceCts.Cancel();
                    // Observe cancellation exceptions from losing tasks to prevent
                    // TaskScheduler.UnobservedTaskException noise
                    _ = cookiePollTask.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
                    _ = timeoutTask.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
                }
                finally
                {
                    wv.NavigationCompleted -= NavHandler;
                }
            }
            if (!IsCurrentLifecycle(generation)) return;
            await WaitForLoginAsync(generation, ct);
        }
        else
        {
            AssistantLogger.Error($"{GetType().Name} login script empty (missing credentials)");
            TryPublishLifecycle(generation, () => IsReady = false);
        }
    }

    private async Task<bool> TrySubmitLoginScriptAsync(
        WebView2 wv,
        string script,
        IReadOnlyList<string>? allowedDomains,
        int generation,
        CancellationToken ct)
    {
        return await TrySubmitLoginScriptCoreAsync(
            currentUri: () => wv.Source,
            executeScriptAsync: guardedScript => wv.ExecuteScriptAsync(guardedScript),
            script,
            allowedDomains,
            generation,
            ct);
    }

    private async Task<bool> TrySubmitLoginScriptCoreAsync(
        Func<Uri?> currentUri,
        Func<string, Task<string>> executeScriptAsync,
        string script,
        IReadOnlyList<string>? allowedDomains,
        int generation,
        CancellationToken ct)
    {
        const int attempts = 10;
        var guardedScript = BuildOriginGuardedScript(script, allowedDomains);

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            if (!IsCurrentLifecycle(generation)) return false;
            ct.ThrowIfCancellationRequested();
            // Defense in depth for the retry window: stop before calling into
            // WebView2 when the current document is already untrusted. The
            // generated script repeats this check inside the same synchronous
            // JavaScript invocation to close the remaining check/execute race.
            if (!IsCredentialInjectionTargetAllowed(currentUri(), allowedDomains))
                return false;
            try
            {
                var result = await executeScriptAsync(guardedScript);
                if (!IsCurrentLifecycle(generation)) return false;
                AssistantLogger.Info($"{GetType().Name} login script submitted={result} attempt={attempt}");
                if (result == "true")
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!IsCurrentLifecycle(generation)) return false;
                AssistantLogger.Error($"{GetType().Name} login script injection failed attempt={attempt}", ex);
            }

            if (attempt < attempts)
            {
                await Task.Delay(500, ct);
                if (!IsCurrentLifecycle(generation)) return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Wraps a sensitive JavaScript expression with an origin check that runs
    /// in the same JavaScript turn. This is the authoritative guard against
    /// navigation racing the C# <see cref="WebView2.Source"/> check.
    /// </summary>
    internal static string BuildOriginGuardedScript(
        string script,
        IReadOnlyList<string>? allowedDomains)
    {
        var normalizedDomains = allowedDomains?
            .Where(domain => !string.IsNullOrWhiteSpace(domain))
            .Select(domain => domain.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray()
            ?? [];
        var domainsJson = JsonSerializer.Serialize(normalizedDomains);
        var expression = script.Trim();
        while (expression.EndsWith(';'))
            expression = expression[..^1].TrimEnd();

        return $@"(function(){{
            const allowed = {domainsJson};
            const host = (location.hostname || '').toLowerCase();
            const trusted = location.protocol === 'https:'
                && allowed.some(domain => host === domain || host.endsWith('.' + domain));
            if (!trusted) return false;
            return {expression};
        }})();";
    }

    internal Task<bool> TrySubmitLoginScriptForTestAsync(
        Func<Uri?> currentUri,
        Func<string, Task<string>> executeScriptAsync,
        string script,
        IReadOnlyList<string>? allowedDomains,
        CancellationToken ct = default) =>
        TrySubmitLoginScriptCoreAsync(
            currentUri,
            executeScriptAsync,
            script,
            allowedDomains,
            CaptureLifecycleGeneration(),
            ct);

    protected Task WaitForLoginAsync(CancellationToken ct = default) =>
        WaitForLoginAsync(CaptureLifecycleGeneration(), ct);

    private async Task WaitForLoginAsync(int generation, CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            if (!IsCurrentLifecycle(generation)) return;
            var loggedIn = await IsLoggedInAsync();
            if (!IsCurrentLifecycle(generation)) return;
            if (loggedIn)
            {
                var verified = await ProbeSessionAsync();
                if (!IsCurrentLifecycle(generation)) return;
                if (verified)
                {
                    var expiry = await GetEarliestCookieExpiryAsync();
                    if (!IsCurrentLifecycle(generation)) return;
                    var now = DateTime.UtcNow;
                    var verifiedUntil = expiry.HasValue && expiry.Value > now
                        ? expiry.Value
                        : now.Add(VerifiedSessionCookieTtl);
                    if (!TryPublishLifecycle(generation, () =>
                        {
                            _lastProbeUtc = now;
                            NextCookieExpiryUtc = verifiedUntil;
                            IsReady = true;
                            OnLoginSuccess();
                        })) return;
                    AssistantLogger.Info($"{GetType().Name} browser login succeeded (verified)");
                    return;
                }
            }
            await Task.Delay(1000, ct);
            if (!IsCurrentLifecycle(generation)) return;
        }
        AssistantLogger.Error($"{GetType().Name} browser login failed after polling");
        TryPublishLifecycle(generation, () => IsReady = false);
    }

    /// <summary>Called after a successful login poll. Subclasses can clear flags here.</summary>
    protected virtual void OnLoginSuccess() { }

    /// <summary>Polls for session cookies every 500ms. Returns when cookies appear.</summary>
    private async Task PollForCookiesAsync(int generation, CancellationToken ct)
    {
        for (int i = 0; i < 20; i++) // 20 × 500ms = 10s max
        {
            if (!IsCurrentLifecycle(generation)) return;
            await Task.Delay(500, ct);
            if (!IsCurrentLifecycle(generation)) return;
            var loggedIn = await IsLoggedInAsync();
            if (!IsCurrentLifecycle(generation) || loggedIn) return;
        }
    }

    /// <summary>Called during each reset and once during disposal. Subclasses can clear sensitive state here.</summary>
    protected virtual void OnDisposing() { }

    // ── Helper: Collect cookies from multiple hosts ────────────────

    protected async Task<List<CookiePayload>> CollectCookiesFromHostsAsync(params string[] hosts)
    {
        var cookies = new List<CookiePayload>();
        if (WebView?.CoreWebView2 == null) return cookies;
        var manager = WebView.CoreWebView2.CookieManager;

        foreach (var host in hosts)
        {
            var hostCookies = await manager.GetCookiesAsync(host);
            foreach (var c in hostCookies)
            {
                cookies.Add(CookiePayload.FromCoreWebView2Cookie(c, new Uri(host).Host));
            }
        }
        return cookies;
    }

    // ── Reset / Dispose ───────────────────────────────────────────

    public void Reset()
    {
        if (_disposed) return;

        // Try to acquire the login gate without blocking to prevent deadlock:
        // Reset() runs on the UI thread; EnsureSessionAsync holds the gate with
        // continuations pending on the UI message pump. A synchronous Wait() here
        // would deadlock. If the gate is held, we mark state as not-ready and null
        // WebView — the in-flight EnsureSessionAsync will see null WebView and bail.
        bool acquired = _loginGate.Wait(0);
        try
        {
            WebView2? wv;
            Form? host;
            lock (_lifecycleGate)
            {
                if (_disposed) return;
                _lifecycleGeneration++;
                _lastProbeUtc = default;
                NextCookieExpiryUtc = null;
                OnDisposing();

                // WebView2 and its host Form must be disposed on the UI thread.
                // Detach them under the same lifecycle lock used by session-state
                // publication so Reset linearizes before or after an old result,
                // never between its generation check and state write.
                wv = WebView;
                host = _hiddenHost;
                WebView = null;
                _hiddenHost = null;
                IsReady = false;
            }

            if (wv is null && host is null) return;
            if (SyncCtx is not null)
            {
                SyncCtx.Post(_ =>
                {
                    wv?.Dispose();
                    host?.Dispose();
                }, null);
            }
            else
            {
                wv?.Dispose();
                host?.Dispose();
            }
        }
        finally
        {
            if (acquired)
            {
                _loginGate.Release();
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifecycleGeneration++;
            OnDisposing();
        }

        // SemaphoreSlim.Dispose does not wake existing WaitAsync callers. Keep
        // this managed gate alive so an operation that already owns it can
        // release the permit and every accepted waiter can drain through the
        // disposed/generation check above. No AvailableWaitHandle is created,
        // so retaining the semaphore does not retain a native wait handle.

        if (SyncCtx is not null)
        {
            SyncCtx.Post(_ =>
            {
                WebView?.Dispose();
                WebView = null;
                _hiddenHost?.Close();
                _hiddenHost?.Dispose();
                _hiddenHost = null;
            }, null);
        }
        else
        {
            WebView?.Dispose();
            WebView = null;
            _hiddenHost?.Close();
            _hiddenHost?.Dispose();
            _hiddenHost = null;
        }
    }

    /// <summary>
    /// Offscreen form that hosts hidden session WebViews.
    /// Uses WS_EX_NOACTIVATE so browser-process focus events
    /// never steal activation from visible windows.
    /// </summary>
    private sealed class OffscreenHost : Form
    {
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        public OffscreenHost()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new System.Drawing.Point(-32000, -32000);
            Size = new System.Drawing.Size(1, 1);
            Opacity = 0;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                return cp;
            }
        }
    }
}
