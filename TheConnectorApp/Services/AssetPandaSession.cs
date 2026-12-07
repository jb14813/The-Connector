using System.Net;
using System.Text;
using System.Text.Json;

namespace TheConnectorApp.Services;

internal sealed class AssetPandaSession : WebViewSessionBase
{
    private const int ProbeSnippetBytes = 32768;
    private readonly AssetPandaConfig _config;
    private string _user = string.Empty;
    private string _pass = string.Empty;
    private bool _credsChanged;

    internal Func<HttpClient>? HttpClientFactoryOverride { get; set; }

    public AssetPandaSession(SynchronizationContext? syncCtx, string dataRoot, AssetPandaConfig config)
        : base(syncCtx, dataRoot)
    {
        _config = config;
    }

    /// <summary>True when credentials have changed since the last successful login.</summary>
    public bool CredsChanged => _credsChanged;

    // Asset Panda can keep auth-looking cookies after idle timeout; verify on each click.
    protected override TimeSpan ProbeCacheTtl => TimeSpan.Zero;

    public void SetCredentials(string? user, string? pass)
    {
        var normalizedUser = user ?? string.Empty;
        var normalizedPass = pass ?? string.Empty;
        var changed = !string.Equals(_user, normalizedUser, StringComparison.Ordinal)
                   || !string.Equals(_pass, normalizedPass, StringComparison.Ordinal);
        _user = normalizedUser;
        _pass = normalizedPass;
        if (changed) _credsChanged = true;
    }

    // ── Abstract overrides ────────────────────────────────────────

    protected override IReadOnlyList<string>? GetAllowedDomains() =>
        ["assetpanda.com", "example.com"];

    protected override Uri GetLoginUri()
    {
        var baseUrl = string.IsNullOrWhiteSpace(_config.BaseUrl) ? "https://login.assetpanda.com" : _config.BaseUrl;
        var loginPath = string.IsNullOrWhiteSpace(_config.LoginPath) ? "/users/sign_in" : _config.LoginPath;
        return new Uri(new Uri(AppendSlash(baseUrl)), loginPath.TrimStart('/'));
    }

    protected override string BuildLoginScript()
    {
        if (string.IsNullOrWhiteSpace(_user) || string.IsNullOrWhiteSpace(_pass)) return string.Empty;
        // Synchronous IIFE that returns a real boolean so
        // WebView2.ExecuteScriptAsync's JSON-serialized result is exactly
        // "true" or "false" — matching the consumer at WebViewSessionBase.
        //
        // 2026-04-26: a previous async-IIFE attempt added a 500ms re-scan for
        // late-render SPA forms. WebView2.ExecuteScriptAsync does NOT await
        // the Promise the change assumed it would; it JSON-serializes the
        // Promise object itself, which produces "{}". The fail-fast check
        // `if (result != "true")` then rejected every login attempt. Reverted
        // to the synchronous form that was working before. If the form ever
        // genuinely needs a pre-scan delay, the right place is the C# side:
        // wait briefly between NavigationCompleted and ExecuteScriptAsync,
        // not inside the script return value.
        return $@"(function(){{
            const u = {JsonSerializer.Serialize(_user)};
            const p = {JsonSerializer.Serialize(_pass)};
            const find = sels => {{
                const acc=[]; sels.forEach(sel=>document.querySelectorAll(sel).forEach(el=>acc.push(el))); return acc;
            }};
            const users = find(['input[type=""email"" i]','input[name*=""email"" i]','input[name*=""user"" i]']);
            const passes = find(['input[type=""password"" i]','input[name*=""pass"" i]']);
            const pick = list => list.find(el => !el.disabled && el.type !== 'hidden' && (el.offsetParent !== null || el.getClientRects().length));
            const setVal = (el, val) => {{
                el.focus();
                try {{
                    const proto = Object.getPrototypeOf(el);
                    const desc = proto && Object.getOwnPropertyDescriptor(proto, 'value');
                    if (desc && desc.set) desc.set.call(el, val);
                    else el.value = val;
                }} catch (_) {{ el.value = val; }}
                el.setAttribute('value', val);
                el.dispatchEvent(new Event('input', {{ bubbles: true }}));
                el.dispatchEvent(new Event('change', {{ bubbles: true }}));
            }};
            const ui = pick(users) || users[0];
            const pi = pick(passes) || passes[0];
            if (ui) setVal(ui, u);
            if (pi) setVal(pi, p);
            let submitted = false;
            if (ui || pi) {{
                const buttons = Array.from(document.querySelectorAll('button,input[type=""button""],input[type=""submit""]'));
                const byText = buttons.find(el => /sign\s*in|log\s*in/i.test((el.innerText || el.value || el.getAttribute('aria-label') || '').trim()));
                const btn = document.querySelector('button[type=""submit""],input[type=""submit""],button[id*=""login"" i],button[id*=""signin"" i],button[name=""commit""],input[name=""commit""]') || byText;
                if (btn && !btn.disabled) {{ btn.click(); submitted = true; }}
                if (!submitted) {{
                    const form = (pi || ui).closest('form');
                    if (form) {{
                        if (form.requestSubmit) form.requestSubmit();
                        else form.submit();
                        submitted = true;
                    }}
                }}
            }}
            return submitted;
        }})();";
    }

    protected override async Task<bool> IsLoggedInAsync()
    {
        if (WebView?.CoreWebView2 == null) return false;
        var manager = WebView.CoreWebView2.CookieManager;
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            GetLoginUri().GetLeftPart(UriPartial.Authority) + "/",
            GetAssetAppBaseUri().GetLeftPart(UriPartial.Authority) + "/"
        };

        foreach (var host in hosts)
        {
            var cookies = await manager.GetCookiesAsync(host);
            if (cookies.Any(c =>
                c.Name.Contains("session", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("remember", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    protected override async Task<DateTime?> GetEarliestCookieExpiryAsync()
    {
        if (WebView?.CoreWebView2 == null) return null;
        var manager = WebView.CoreWebView2.CookieManager;
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            GetLoginUri().GetLeftPart(UriPartial.Authority) + "/",
            GetAssetAppBaseUri().GetLeftPart(UriPartial.Authority) + "/"
        };

        DateTime? earliest = null;
        foreach (var host in hosts)
        {
            var cookies = await manager.GetCookiesAsync(host);
            foreach (var c in cookies)
            {
                if (c.Name.Contains("session", StringComparison.OrdinalIgnoreCase) ||
                    c.Name.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                    c.Name.Contains("remember", StringComparison.OrdinalIgnoreCase))
                {
                    if (c.Expires <= DateTime.UnixEpoch) continue;
                    var exp = c.Expires.ToUniversalTime();
                    if (!earliest.HasValue || exp < earliest.Value)
                        earliest = exp;
                }
            }
        }
        return earliest;
    }

    protected override async Task<bool> ProbeSessionAsync()
    {
        try
        {
            using var http = await CreateAssetHttpClientWithCookiesAsync();
            var probeUrl = new Uri(GetAssetAppBaseUri(), "reports?report_type=entity_report");
            using var resp = await http.GetAsync(probeUrl, HttpCompletionOption.ResponseHeadersRead);
            var code = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? probeUrl.ToString();
            if (code >= 200 && code < 300)
            {
                var snippet = await ReadProbeSnippetAsync(resp);
                var isLoginPage = LooksLikeLoginPage(finalUrl, snippet);
                AssistantLogger.Info($"AssetPanda probe result: {code} isLoginPage={isLoginPage} finalUrl={finalUrl} bytesRead={Encoding.UTF8.GetByteCount(snippet)}");
                return !isLoginPage;
            }
            if (code >= 300 && code < 400)
            {
                return IsAuthenticatedRedirect(probeUrl, resp.Headers.Location);
            }
            return false;
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("AssetPanda probe failed", ex);
            return false;
        }
    }

    internal static bool LooksLikeLoginPage(string? finalUrl, string? html)
    {
        if (!string.IsNullOrWhiteSpace(finalUrl) &&
            Uri.TryCreate(finalUrl, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath;
            if (path.Contains("/users/sign_in", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("sign_in", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/login", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/login", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        else if (!string.IsNullOrWhiteSpace(finalUrl) &&
                 (finalUrl.Contains("/users/sign_in", StringComparison.OrdinalIgnoreCase) ||
                  finalUrl.Contains("sign_in", StringComparison.OrdinalIgnoreCase) ||
                  finalUrl.Equals("/login", StringComparison.OrdinalIgnoreCase) ||
                  finalUrl.EndsWith("/login", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        if (html.Contains("/users/sign_in", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("user[email]", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("user_password", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var hasPasswordField = html.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase) ||
                               html.Contains("type='password'", StringComparison.OrdinalIgnoreCase);
        var hasLoginCopy = html.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
                           html.Contains("log in", StringComparison.OrdinalIgnoreCase) ||
                           html.Contains("login", StringComparison.OrdinalIgnoreCase);

        return hasPasswordField && hasLoginCopy;
    }

    internal Task<bool> ProbeSessionForTestAsync() => ProbeSessionAsync();

    internal bool IsAuthenticatedRedirect(Uri requestUri, Uri? location)
    {
        if (location is null || string.IsNullOrWhiteSpace(location.OriginalString))
        {
            return false;
        }

        Uri target;
        try
        {
            target = location.IsAbsoluteUri ? location : new Uri(requestUri, location);
        }
        catch (UriFormatException)
        {
            return false;
        }

        return IsCredentialInjectionTargetAllowed(target, GetAllowedDomains())
            && !LooksLikeLoginPage(target.ToString(), string.Empty);
    }

    private static async Task<string> ReadProbeSnippetAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[ProbeSnippetBytes];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead));
            if (read == 0) break;
            totalRead += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, totalRead);
    }

    // v7.12.0: the visible window runs in its own private profile, so it gets
    // every Asset Panda cookie the shared profile holds, not only the login and
    // app hosts' cookies. Every Asset Panda URL the app opens is on an allowed
    // host (GetAssetSearchUrl enforces it), so this covers the target too.
    public override Task<List<CookiePayload>> CollectCookiesAsync() =>
        CollectCookiesForAllowedDomainsAsync();

    // 2026-09-10 (v7.12.2): Asset Panda remembers the first search of a login
    // session and ignores later search URLs. The first launch after app start
    // works because startup wipes the WebView2 profile, so its login is a
    // brand-new session. Every launch now starts the same way: Asset Panda's
    // cookies (and only Asset Panda's; Quickbase shares this profile) are
    // cleared, then the usual forced login runs. Windows already open keep the
    // private copies of their own session.
    private static readonly IReadOnlyList<string> FreshLoginCookieDomains = ["assetpanda.com"];

    internal static bool ClearedForFreshLogin(string cookieDomain) =>
        !string.IsNullOrWhiteSpace(cookieDomain)
        && IsHostAllowed(cookieDomain.TrimStart('.'), FreshLoginCookieDomains);

    /// <summary>
    /// Clears Asset Panda's cookies ahead of a fresh login and returns the
    /// <see cref="SessionFingerprint"/> of the session they held, so the caller
    /// can confirm the login replaced that session.
    /// </summary>
    internal async Task<string> ClearCookiesForFreshLoginAsync()
    {
        if (WebView?.CoreWebView2 == null) return string.Empty;
        // 2026-10-07 (v8.1.1): abort the previous page's pending loads first.
        // The landing page of the warmup's or the last launch's login may still
        // be fetching; a response that arrived after the clear would set the
        // old session cookie back, and the new window would open on the old
        // session and show its remembered search.
        // v8.1.2: Stop() was not enough. The landing page's scripts keep
        // polling Asset Panda for as long as the app sits, so after a long idle
        // a poll's response could still land between the clear and the login.
        // Parking on about:blank unloads the page and its scripts for good
        // (see WebViewSessionBase.ParkAsync).
        await ParkAsync();
        if (WebView?.CoreWebView2 == null) return string.Empty;
        var manager = WebView.CoreWebView2.CookieManager;
        // An empty URI returns every cookie in the profile.
        var all = await manager.GetCookiesAsync(string.Empty);
        var cleared = SessionFingerprint(all.Select(c => CookiePayload.FromCoreWebView2Cookie(c, string.Empty)));
        foreach (var cookie in all)
        {
            if (ClearedForFreshLogin(cookie.Domain)) manager.DeleteCookie(cookie);
        }
        return cleared;
    }

    /// <summary>The <see cref="SessionFingerprint"/> of the profile's current Asset Panda cookies.</summary>
    internal async Task<string> GetSessionFingerprintAsync()
    {
        if (WebView?.CoreWebView2 == null) return string.Empty;
        var all = await WebView.CoreWebView2.CookieManager.GetCookiesAsync(string.Empty);
        return SessionFingerprint(all.Select(c => CookiePayload.FromCoreWebView2Cookie(c, string.Empty)));
    }

    // The same session-bearing cookie names IsLoggedInAsync looks for.
    internal static bool IsSessionCookieName(string name) =>
        name.Contains("session", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("remember", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A stable fingerprint of the Asset Panda session: one "domain|name=value"
    /// line per session-bearing cookie on an Asset Panda host, sorted. Empty
    /// when there is no session. Equal fingerprints mean the same session.
    /// </summary>
    internal static string SessionFingerprint(IEnumerable<CookiePayload> cookies) =>
        string.Join("\n", cookies
            .Where(c => ClearedForFreshLogin(c.Domain) && IsSessionCookieName(c.Name))
            .Select(c => $"{c.Domain.TrimStart('.')}|{c.Name}={c.Value}")
            .OrderBy(line => line, StringComparer.Ordinal));

    /// <summary>
    /// True when a fresh login left the session cookies exactly as they were
    /// before the clear: the old session leaked back (see
    /// <see cref="ClearCookiesForFreshLoginAsync"/>) and a window seeded from
    /// it would show the old session's search. No session before the clear,
    /// or none after the login, is not a leak.
    /// </summary>
    internal static bool FreshLoginKeptPreviousSession(string before, string after) =>
        !string.IsNullOrEmpty(before) && string.Equals(before, after, StringComparison.Ordinal);

    protected override void OnLoginSuccess()
    {
        _credsChanged = false;
    }

    // ── Public helpers ────────────────────────────────────────────

    private async Task<HttpClient> CreateAssetHttpClientWithCookiesAsync()
    {
        var factoryOverride = HttpClientFactoryOverride;
        if (factoryOverride is not null)
        {
            return factoryOverride();
        }

        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true,
            AllowAutoRedirect = false
        };

        try
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                GetLoginUri().GetLeftPart(UriPartial.Authority) + "/",
                GetAssetAppBaseUri().GetLeftPart(UriPartial.Authority) + "/"
            };

            foreach (var host in hosts)
            {
                if (WebView?.CoreWebView2 == null) continue;
                var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync(host);
                foreach (var c in cookies)
                {
                    try
                    {
                        handler.CookieContainer.Add(
                            CookiePayload.FromCoreWebView2Cookie(c, new Uri(host).Host)
                                .ToSystemNetCookie());
                    }
                    catch
                    {
                        // ignore bad cookie entries
                    }
                }
            }

            var client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
            return client;
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    public string GetAssetSearchUrl(string identifier, bool assetItems = false)
    {
        // Three Asset Panda destinations:
        //   assetItems  → asset_items     (AssetID-only spare hardware; flag set by caller)
        //   SN value    → capture_systems (self-describing SN-### value)
        //   else        → locations       (tail / everything else)
        // The flag is required because an AssetID (e.g. "31800") is not self-describing
        // the way an SN-### value is. IsValidSnSerialString is the canonical SN predicate.
        string pathTemplate;
        if (assetItems)
        {
            pathTemplate = string.IsNullOrWhiteSpace(_config.AssetItemsSearchPath)
                ? "/asset_items?search_term={tail}"
                : _config.AssetItemsSearchPath;
        }
        else if (TailEntry.IsValidSnSerialString(identifier))
        {
            pathTemplate = string.IsNullOrWhiteSpace(_config.SnSearchPath)
                ? "/capture_systems?search_term={tail}"
                : _config.SnSearchPath;
        }
        else
        {
            pathTemplate = string.IsNullOrWhiteSpace(_config.SearchPath)
                ? "/locations?search_term={tail}#linked-changes-log-block"
                : _config.SearchPath;
        }
        var path = pathTemplate.Replace("{tail}", Uri.EscapeDataString(identifier));
        var target = new Uri(GetAssetSearchBaseUri(), path.TrimStart('/'));
        if (!IsCredentialInjectionTargetAllowed(target, GetAllowedDomains()))
        {
            throw new InvalidOperationException(
                "AssetPanda search URL must use HTTPS and an allowed host.");
        }
        return target.ToString();
    }

    protected override void OnDisposing()
    {
        _user = string.Empty;
        _pass = string.Empty;
        _credsChanged = false;
    }

    // ── Private helpers ───────────────────────────────────────────

    private Uri GetAssetAppBaseUri()
    {
        var appBase = string.IsNullOrWhiteSpace(_config.AppBaseUrl)
            ? (string.IsNullOrWhiteSpace(_config.BaseUrl) ? "https://login.assetpanda.com" : _config.BaseUrl)
            : _config.AppBaseUrl;
        if (!Uri.TryCreate(AppendSlash(appBase), UriKind.Absolute, out var appBaseUri)
            || !IsCredentialInjectionTargetAllowed(appBaseUri, GetAllowedDomains()))
        {
            throw new InvalidOperationException(
                "AssetPanda app URL must use HTTPS and an allowed host.");
        }
        return appBaseUri;
    }

    private Uri GetAssetSearchBaseUri()
    {
        return GetAssetAppBaseUri();
    }

    private static string AppendSlash(string value) => value.EndsWith("/") ? value : value + "/";
}
