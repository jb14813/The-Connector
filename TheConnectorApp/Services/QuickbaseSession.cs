using System.Net;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace TheConnectorApp.Services;

internal sealed class QuickbaseSession : WebViewSessionBase
{
    internal static IReadOnlyList<string> TrustedDomains { get; } =
        ["quickbase.com", "example.com", "your-realm.quickbase.com"];

    private readonly AppConfig _endpoints;
    private string _user = string.Empty;
    private string _pass = string.Empty;
    private bool _credsChanged;

    internal Func<HttpClient>? HttpClientFactoryOverride { get; set; }

    public QuickbaseSession(SynchronizationContext? syncCtx, string dataRoot, AppConfig endpoints)
        : base(syncCtx, dataRoot)
    {
        _endpoints = endpoints;
    }

    /// <summary>True when credentials have changed since the last successful login.</summary>
    public bool CredsChanged => _credsChanged;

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

    protected override IReadOnlyList<string>? GetAllowedDomains() => TrustedDomains;

    protected override Uri GetLoginUri()
    {
        var realm = string.IsNullOrWhiteSpace(_endpoints.QuickbaseRealm)
            ? "your-realm.quickbase.com"
            : _endpoints.QuickbaseRealm;
        var loginPath = string.IsNullOrWhiteSpace(_endpoints.LoginPath)
            ? "/db/main?a=signin"
            : _endpoints.LoginPath;
        return new Uri($"https://{realm}{loginPath}");
    }

    protected override string BuildLoginScript()
    {
        if (string.IsNullOrWhiteSpace(_user) || string.IsNullOrWhiteSpace(_pass)) return string.Empty;
        return $@"(function(){{
            const u = {JsonSerializer.Serialize(_user)};
            const p = {JsonSerializer.Serialize(_pass)};
            const find = sels => {{
                const acc=[]; sels.forEach(sel=>document.querySelectorAll(sel).forEach(el=>acc.push(el))); return acc;
            }};
            const users = find(['input[name=""loginid""]','input[id=""loginid""]','input[type=""email"" i]','input[name*=""user"" i]','input[name*=""email"" i]']);
            const passes = find(['input[type=""password"" i]','input[name=""password""]','input[name*=""pass"" i]']);
            const pick = list => list.find(el => !el.disabled && el.type !== 'hidden' && (el.offsetParent !== null || el.getClientRects().length));
            const setVal = (el, val) => {{ el.focus(); el.value = val; el.setAttribute('value', val); el.dispatchEvent(new Event('input', {{ bubbles: true }})); el.dispatchEvent(new Event('change', {{ bubbles: true }})); }};
            const ui = pick(users) || users[0];
            const pi = pick(passes) || passes[0];
            if (ui) setVal(ui, u);
            if (pi) setVal(pi, p);
            let submitted = false;
            if (ui || pi) {{
                const btn = document.querySelector('button[type=""submit""],input[type=""submit""],button[id*=""login"" i],button[id*=""signin"" i],#signin_btn');
                if (btn) {{ btn.click(); submitted = true; }}
            }}
            return submitted;
        }})();";
    }

    protected override async Task<bool> IsLoggedInAsync()
    {
        if (WebView?.CoreWebView2 == null) return false;
        var manager = WebView.CoreWebView2.CookieManager;
        var host = GetLoginUri().GetLeftPart(UriPartial.Authority) + "/";
        var cookies = await manager.GetCookiesAsync(host);
        return cookies.Any(c =>
            c.Name.Equals("TICKET", StringComparison.OrdinalIgnoreCase) ||
            c.Name.Contains("session", StringComparison.OrdinalIgnoreCase) ||
            c.Name.Contains("auth", StringComparison.OrdinalIgnoreCase));
    }

    protected override async Task<DateTime?> GetEarliestCookieExpiryAsync()
    {
        if (WebView?.CoreWebView2 == null) return null;
        var manager = WebView.CoreWebView2.CookieManager;
        var host = GetLoginUri().GetLeftPart(UriPartial.Authority) + "/";
        var cookies = await manager.GetCookiesAsync(host);

        DateTime? earliest = null;
        foreach (var c in cookies)
        {
            if (c.Name.Equals("TICKET", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("session", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("auth", StringComparison.OrdinalIgnoreCase))
            {
                if (c.Expires <= DateTime.UnixEpoch) continue;
                var exp = c.Expires.ToUniversalTime();
                if (!earliest.HasValue || exp < earliest.Value)
                    earliest = exp;
            }
        }
        return earliest;
    }

    protected override async Task<bool> ProbeSessionAsync()
    {
        try
        {
            var realm = string.IsNullOrWhiteSpace(_endpoints.QuickbaseRealm)
                ? "your-realm.quickbase.com"
                : _endpoints.QuickbaseRealm;
            var probeUri = new Uri($"https://{realm}/db/main");
            if (!IsCredentialInjectionTargetAllowed(probeUri, TrustedDomains))
            {
                AssistantLogger.Warn(
                    "Quickbase session probe blocked because the configured realm is not an allowed HTTPS origin");
                return false;
            }

            var probeUrl = probeUri.ToString();
            AssistantLogger.Info($"Quickbase session probe {probeUrl}");

            using var http = await CreateQuickbaseHttpClientWithCookiesAsync();
            // ResponseHeadersRead avoids buffering the entire page body.
            using var resp = await http.GetAsync(probeUrl, HttpCompletionOption.ResponseHeadersRead);
            var code = (int)resp.StatusCode;
            var finalUri = resp.RequestMessage?.RequestUri;
            var finalUrl = finalUri?.ToString() ?? string.Empty;

            if (finalUri is null
                || !string.Equals(probeUri.Scheme, finalUri.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(probeUri.Host, finalUri.Host, StringComparison.OrdinalIgnoreCase)
                || probeUri.Port != finalUri.Port)
            {
                AssistantLogger.Warn($"Quickbase probe rejected final origin url={finalUrl}");
                return false;
            }

            // Fast check: did the redirect chain land us on a sign-in URL?
            if (finalUrl.IndexOf("SignIn", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                AssistantLogger.Info($"Quickbase probe result: redirected to login url={finalUrl}");
                return false;
            }

            if (code >= 200 && code < 300)
            {
                // Read only the first 16 KB — enough to detect the login form
                // without downloading the entire dashboard page.
                using var stream = await resp.Content.ReadAsStreamAsync();
                var buffer = new byte[16384];
                int totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer, totalRead, buffer.Length - totalRead);
                    if (read == 0) break;
                    totalRead += read;
                }
                var snippet = System.Text.Encoding.UTF8.GetString(buffer, 0, totalRead);

                bool isLoginPage = snippet.IndexOf("\"loginid\"", StringComparison.OrdinalIgnoreCase) >= 0
                                || snippet.IndexOf("'loginid'", StringComparison.OrdinalIgnoreCase) >= 0
                                || snippet.IndexOf("a=SignIn", StringComparison.OrdinalIgnoreCase) >= 0;

                AssistantLogger.Info($"Quickbase probe result: {code} isLoginPage={isLoginPage} finalUrl={finalUrl} bytesRead={totalRead}");
                return !isLoginPage;
            }

            AssistantLogger.Info($"Quickbase probe result: {code} signedIn=false");
            return false;
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Quickbase probe failed", ex);
            return false;
        }
    }

    internal Task<bool> ProbeSessionForTestAsync() => ProbeSessionAsync();

    private async Task<HttpClient> CreateQuickbaseHttpClientWithCookiesAsync()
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
            AllowAutoRedirect = true
        };

        try
        {
            var host = GetLoginUri().GetLeftPart(UriPartial.Authority) + "/";
            if (WebView?.CoreWebView2 != null)
            {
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
                Timeout = TimeSpan.FromSeconds(15)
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

    public override async Task<List<CookiePayload>> CollectCookiesAsync()
    {
        var realm = string.IsNullOrWhiteSpace(_endpoints.QuickbaseRealm)
            ? "your-realm.quickbase.com"
            : _endpoints.QuickbaseRealm;
        var host = $"https://{realm}/";
        return await CollectCookiesFromHostsAsync(host);
    }

    protected override void OnLoginSuccess()
    {
        _credsChanged = false;
    }

    protected override void OnDisposing()
    {
        _user = string.Empty;
        _pass = string.Empty;
        _credsChanged = false;
    }

    // ── Public helpers (moved from AssistantManager) ──────────────

    public TableConfig? ResolveTable(string key)
    {
        return _endpoints.Tables.FirstOrDefault(t => key.Equals(t.Name, StringComparison.OrdinalIgnoreCase));
    }

    public string BuildQuickbaseUrl(TableConfig table, string tail)
    {
        if (string.IsNullOrWhiteSpace(table.DBID))
        {
            throw new InvalidOperationException("Quickbase table ID is required.");
        }

        var realm = string.IsNullOrWhiteSpace(_endpoints.QuickbaseRealm)
            ? "your-realm.quickbase.com"
            : _endpoints.QuickbaseRealm;
        var baseUrl = $"https://{realm}/db/{Uri.EscapeDataString(table.DBID)}";
        var hasReport = !string.IsNullOrWhiteSpace(table.ReportID);
        var queryParts = new List<string> { "a=td" };

        if (hasReport)
        {
            queryParts.Add($"qid={Uri.EscapeDataString(table.ReportID)}");
        }

        if (!string.IsNullOrWhiteSpace(tail) && hasReport)
        {
            if (table.FilterFieldId.HasValue && table.FilterFieldId.Value > 0)
            {
                var op = string.IsNullOrWhiteSpace(table.FilterOp) ? "CT" : table.FilterOp;
                var criteria = $"{{{table.FilterFieldId}.{op}.'{tail}'}}";
                queryParts.Add($"query={Uri.EscapeDataString($"({criteria})")}");
            }
            else
            {
                queryParts.Add($"v0={Uri.EscapeDataString(tail)}");
            }
        }

        var url = $"{baseUrl}?{string.Join("&", queryParts)}";

        // When no report is specified, append #facetKeyword for JS-based search injection
        if (!hasReport && !string.IsNullOrWhiteSpace(tail))
        {
            url += $"#facetKeyword={Uri.EscapeDataString(tail)}";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)
            || !IsCredentialInjectionTargetAllowed(target, TrustedDomains))
        {
            throw new InvalidOperationException("Quickbase URL must use HTTPS and an allowed host.");
        }

        return url;
    }
}
