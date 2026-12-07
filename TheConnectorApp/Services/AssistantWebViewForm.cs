using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace TheConnectorApp.Services;

[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
    Justification = "The Form control tree owns these child controls; OnFormClosed also explicitly tears down WebView2 event handlers and the WebView control.")]
internal sealed class AssistantWebViewForm : Form
{
    private readonly WebView2 _webView;
    private readonly Panel _headerPanel;
    private readonly Button _backButton;
    private readonly TextBox _urlBox;
    private readonly Button _copyButton;
    private readonly string _initialUrl;
    private readonly List<CookiePayload> _cookies;
    private volatile bool _formClosed;
    private readonly CoreWebView2Environment _environment;
    private readonly string? _searchTerm;
    private readonly string? _contentScript;
    private volatile bool _searchApplied;
    private readonly Label _loadingLabel;
    private readonly AssistantViewerProfile _profile;

    private static string PlacementPath => Path.Combine(AppPaths.LocalDataRoot, "assistant", "webview-window.json");

    private AssistantWebViewForm(CoreWebView2Environment environment, string url, List<CookiePayload> cookies, string? searchTerm, string? contentScript, AssistantViewerProfile profile)
    {
        _environment = environment;
        _initialUrl = url;
        _cookies = cookies;
        _profile = profile;
        _searchTerm = string.IsNullOrWhiteSpace(searchTerm) ? null : searchTerm;
        _contentScript = string.IsNullOrWhiteSpace(contentScript) ? null : contentScript;

        Width = 1200;
        Height = 800;
        StartPosition = FormStartPosition.CenterScreen;
        Text = "Assistant Viewer";

        _backButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Text = "< Back",
            Enabled = false,
            Margin = new Padding(0, 0, 8, 0),
            Padding = new Padding(8, 4, 8, 4)
        };
        _backButton.Click += (_, _) => GoBack();

        _urlBox = new TextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0),
            TabStop = false
        };

        _copyButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Text = "Copy",
            Margin = new Padding(8, 0, 0, 0),
            Padding = new Padding(10, 4, 10, 4)
        };
        _copyButton.Click += (_, _) => CopyUrlToClipboard();

        _headerPanel = BuildHeaderPanel();

        _loadingLabel = new Label
        {
            Text = "Loading...",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font(SystemFonts.DefaultFont.FontFamily, 14f, FontStyle.Regular),
            ForeColor = SystemColors.GrayText,
            BackColor = SystemColors.Window
        };

        _webView = new WebView2
        {
            Dock = DockStyle.Fill
        };

        Controls.Add(_webView);
        Controls.Add(_loadingLabel);
        Controls.Add(_headerPanel);
        _webView.NavigationCompleted += WebView_NavigationCompleted;
        ApplySavedPlacement();
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "After Show succeeds, WinForms owns the visible form until the user closes it; every Show or initialization failure is disposed below.")]
    public static async Task ShowAsync(CoreWebView2Environment environment, string url, List<CookiePayload> cookies, string? searchTerm = null, string? contentScript = null, AssistantViewerProfile? profile = null)
    {
        var form = new AssistantWebViewForm(environment, url, cookies, searchTerm, contentScript, profile ?? AssistantViewerProfile.Shared);
        try
        {
            form.Show();
            await form.InitializeAsync();
        }
        catch { form.Dispose(); throw; }
    }

    private Panel BuildHeaderPanel()
    {
        var layout = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.ColumnStyles.Clear();
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        layout.Controls.Add(_backButton, 0, 0);
        layout.Controls.Add(_urlBox, 1, 0);
        layout.Controls.Add(_copyButton, 2, 0);

        var panel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 46,
            Padding = new Padding(8, 8, 8, 6),
            BackColor = SystemColors.ControlLight
        };
        panel.Controls.Add(layout);
        return panel;
    }

    private async Task InitializeAsync()
    {
        if (_profile.IsPrivate)
        {
            // v7.12.0: an in-memory profile of its own. Nothing this window
            // stores reaches, or comes from, the hidden login or any other
            // window, and WebView2 discards it when the window closes. The
            // cookies seeded below give it the login.
            var options = _environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = _profile.ProfileName ?? $"AssistantViewer-{Guid.NewGuid():N}";
            options.IsInPrivateModeEnabled = true;
            await _webView.EnsureCoreWebView2Async(_environment, options);
        }
        else
        {
            await _webView.EnsureCoreWebView2Async(_environment);
        }
        // User may have closed the form during the async init
        if (_formClosed) return;
        if (_webView.CoreWebView2 != null)
        {
            _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _webView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            // Navigate popup links (target="_blank", window.open) in the current
            // WebView instead of opening an uncontrolled browser window without cookies.
            _webView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                _webView.Source = new Uri(args.Uri);
            };

            _webView.CoreWebView2.HistoryChanged += CoreWebView2_HistoryChanged;
            _webView.CoreWebView2.DocumentTitleChanged += CoreWebView2_DocumentTitleChanged;
            _webView.CoreWebView2.SourceChanged += CoreWebView2_SourceChanged;

            if (!string.IsNullOrWhiteSpace(_contentScript))
            {
                try
                {
                    await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(_contentScript);
                }
                catch
                {
                    // Non-fatal if script inject fails.
                }
            }

            if (_cookies.Count > 0)
            {
                var manager = _webView.CoreWebView2.CookieManager;
                foreach (var c in _cookies)
                {
                    var cookie = manager.CreateCookie(c.Name, c.Value, c.Domain, c.Path);
                    c.ApplyToBrowserCookie(
                        new CoreWebView2CookieAdapter(cookie),
                        DateTime.UtcNow.AddHours(4));
                    manager.AddOrUpdateCookie(cookie);
                }
            }
        }

        _webView.Source = new Uri(_initialUrl);
        _loadingLabel.Visible = false;
        UpdateNavigationUi();
        UpdateTitleBar();
        UpdateUrlBar();
    }

    private void WebView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        UpdateNavigationUi();
        UpdateTitleBar();
        UpdateUrlBar();
        if (!e.IsSuccess || string.IsNullOrWhiteSpace(_searchTerm))
        {
            return;
        }

        _ = ApplySearchTermAsync(_searchTerm!)
            .ContinueWith(t => AssistantLogger.Error("ApplySearchTermAsync failed", t.Exception?.InnerException), TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task ApplySearchTermAsync(string searchTerm)
    {
        if (_searchApplied || _webView.CoreWebView2 is null) return;

        const int attempts = 10;
        for (int i = 0; i < attempts && !_searchApplied; i++)
        {
            if (_formClosed) return;
            try
            {
                var script = BuildQuickbaseSearchScript(searchTerm, _webView.Source);
                if (string.IsNullOrWhiteSpace(script)) return;
                var raw = await _webView.ExecuteScriptAsync(script);
                var result = UnwrapScriptResult(raw);
                if (!string.IsNullOrWhiteSpace(result) &&
                    (result.Contains("applied", StringComparison.OrdinalIgnoreCase) ||
                     result.Contains("kanban", StringComparison.OrdinalIgnoreCase) ||
                     result.Contains("grid", StringComparison.OrdinalIgnoreCase)))
                {
                    _searchApplied = true;
                    return;
                }
            }
            catch
            {
                // ignore and retry
            }

            await Task.Delay(800);
        }
    }

    internal static string BuildQuickbaseSearchScript(string searchTerm, Uri? currentUri)
    {
        if (!WebViewSessionBase.IsCredentialInjectionTargetAllowed(
                currentUri,
                QuickbaseSession.TrustedDomains))
        {
            return string.Empty;
        }

        var serialized = JsonSerializer.Serialize(searchTerm);
        var payload = $@"
(function(){{
    const desired = ({serialized} || '').trim() || new URLSearchParams(location.search).get('v0') || '';
    if (!desired) return 'no-term';

    const setVal = (el, val) => {{
        if (!el) return false;
        try {{
            const proto = Object.getPrototypeOf(el);
            const desc = proto && Object.getOwnPropertyDescriptor(proto, 'value');
            if (desc && desc.set) desc.set.call(el, val);
            else el.value = val;
        }} catch (_) {{ el.value = val; }}
        el.dispatchEvent(new Event('input', {{ bubbles: true }}));
        el.dispatchEvent(new Event('change', {{ bubbles: true }}));
        el.dispatchEvent(new KeyboardEvent('keydown', {{ key: 'Enter', bubbles: true }}));
        el.dispatchEvent(new KeyboardEvent('keyup', {{ key: 'Enter', bubbles: true }}));
        el.dispatchEvent(new KeyboardEvent('keypress', {{ key: 'Enter', bubbles: true }}));
        try {{ el.blur(); }} catch (_) {{}}
        try {{ if (document.activeElement && document.activeElement !== document.body) document.activeElement.blur(); }} catch (_) {{}}
        return true;
    }};

    const applyToDoc = (doc) => {{
        if (!doc) return '';
        // Kanban-style search
        const kanban = doc.querySelector('#facetKeyword');
        if (kanban) {{
            setVal(kanban, desired);
            return 'applied-kanban';
        }}

        // Grid/standard search
        const grid = doc.querySelector('input#searchBox, input#searchbox, input#search, input[name=""q""], input[name*=""search"" i], input[id*=""search"" i], input[placeholder*=""search"" i], input[aria-label*=""search"" i]');
        if (grid) {{
            setVal(grid, desired);
            return 'applied-grid';
        }}
        return '';
    }};

    const applyAll = (win) => {{
        if (!win) return '';
        try {{
            const res = applyToDoc(win.document);
            if (res) return res;
            const frames = win.frames || [];
            for (let i = 0; i < frames.length; i++) {{
                try {{
                    const r = applyAll(frames[i]);
                    if (r) return r;
                }} catch (_) {{}}
            }}
        }} catch (_) {{}}
        return '';
    }};

    return applyAll(window) || 'pending';
}})();";
        return WebViewSessionBase.BuildOriginGuardedScript(
            payload,
            QuickbaseSession.TrustedDomains);
    }

    private static string UnwrapScriptResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try { return JsonSerializer.Deserialize<string>(raw) ?? string.Empty; }
        catch { return raw.Trim('"'); }
    }

    private void CoreWebView2_HistoryChanged(object? sender, object e) => UpdateNavigationUi();
    private void CoreWebView2_DocumentTitleChanged(object? sender, object e) => UpdateTitleBar();
    private void CoreWebView2_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e) => UpdateUrlBar();

    private void GoBack()
    {
        if (_webView.CoreWebView2?.CanGoBack == true)
        {
            try { _webView.CoreWebView2.GoBack(); } catch { /* ignored */ }
        }
    }

    private void CopyUrlToClipboard()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_urlBox.Text))
            {
                Clipboard.SetText(_urlBox.Text);
            }
        }
        catch
        {
            // ignore clipboard failures
        }
    }

    private void UpdateNavigationUi()
    {
        if (_formClosed) return;
        var canGoBack = _webView.CoreWebView2?.CanGoBack == true;
        if (InvokeRequired)
        {
            try { BeginInvoke(new MethodInvoker(() => _backButton.Enabled = canGoBack)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }

        _backButton.Enabled = canGoBack;
    }

    private void UpdateTitleBar()
    {
        if (_formClosed) return;
        string displayTitle = "Assistant Viewer";
        try
        {
            var title = _webView.CoreWebView2?.DocumentTitle;
            if (!string.IsNullOrWhiteSpace(title))
            {
                displayTitle = title.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(_webView.Source?.Host))
            {
                displayTitle = _webView.Source.Host;
            }
        }
        catch
        {
            // ignore title retrieval failures
        }

        var windowTitle = string.Equals(displayTitle, "Assistant Viewer", StringComparison.OrdinalIgnoreCase)
            ? "Assistant Viewer"
            : $"Assistant Viewer - {displayTitle}";

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new MethodInvoker(() =>
                {
                    Text = windowTitle;
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }

        Text = windowTitle;
    }

    private void UpdateUrlBar()
    {
        if (_formClosed) return;
        var url = _webView.Source?.ToString() ?? string.Empty;
        if (InvokeRequired)
        {
            try { BeginInvoke(new MethodInvoker(() => _urlBox.Text = url)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }

        _urlBox.Text = url;
    }

    private void ApplySavedPlacement()
    {
        try
        {
            if (!File.Exists(PlacementPath))
            {
                return;
            }

            var json = File.ReadAllText(PlacementPath);
            var state = JsonSerializer.Deserialize<WindowPlacement>(json);
            if (state is null || state.Width <= 200 || state.Height <= 200)
            {
                return;
            }

            var desiredLocation = new Point(state.X, state.Y);
            var desiredSize = new Size(state.Width, state.Height);
            var targetBounds = new Rectangle(desiredLocation, desiredSize);
            var visible = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(targetBounds));

            StartPosition = FormStartPosition.Manual;
            Size = desiredSize;
            if (visible)
            {
                Location = desiredLocation;
            }

            if (state.Maximized)
            {
                WindowState = FormWindowState.Maximized;
            }
        }
        catch
        {
            // ignore placement issues and fall back to defaults
        }
    }

    private void PersistPlacement()
    {
        try
        {
            var dir = Path.GetDirectoryName(PlacementPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            var state = new WindowPlacement
            {
                X = bounds.X,
                Y = bounds.Y,
                Width = bounds.Width,
                Height = bounds.Height,
                Maximized = WindowState == FormWindowState.Maximized
            };

            var json = JsonSerializer.Serialize(state);
            File.WriteAllText(PlacementPath, json);
        }
        catch
        {
            // ignore persistence errors
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _formClosed = true;
        PersistPlacement();

        if (_webView.CoreWebView2 is not null)
        {
            _webView.CoreWebView2.HistoryChanged -= CoreWebView2_HistoryChanged;
            _webView.CoreWebView2.DocumentTitleChanged -= CoreWebView2_DocumentTitleChanged;
            _webView.CoreWebView2.SourceChanged -= CoreWebView2_SourceChanged;
        }
        _webView.NavigationCompleted -= WebView_NavigationCompleted;
        _webView.Dispose();

        base.OnFormClosed(e);
    }

    private sealed class WindowPlacement
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }
    }
}

internal sealed class CookiePayload
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
    public DateTime? Expires { get; set; }
    public bool IsSecure { get; set; }
    public bool IsHttpOnly { get; set; }
    public CoreWebView2CookieSameSiteKind SameSite { get; set; }

    internal static CookiePayload FromCoreWebView2Cookie(
        CoreWebView2Cookie cookie,
        string fallbackDomain) =>
        FromBrowserCookie(new CoreWebView2CookieAdapter(cookie), fallbackDomain);

    internal static CookiePayload FromBrowserCookie(
        IBrowserCookie cookie,
        string fallbackDomain)
    {
        var isSession = cookie.Expires <= DateTime.UnixEpoch;
        return new CookiePayload
        {
            Name = cookie.Name,
            Value = cookie.Value,
            Domain = string.IsNullOrWhiteSpace(cookie.Domain)
                ? fallbackDomain
                : cookie.Domain.TrimStart('.'),
            Path = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
            Expires = isSession ? null : cookie.Expires.ToUniversalTime(),
            IsSecure = cookie.IsSecure,
            IsHttpOnly = cookie.IsHttpOnly,
            SameSite = cookie.SameSite
        };
    }

    internal void ApplyToBrowserCookie(IBrowserCookie cookie, DateTime sessionFallbackExpiry)
    {
        cookie.Expires = (Expires ?? sessionFallbackExpiry).ToUniversalTime();
        cookie.IsSecure = IsSecure;
        cookie.IsHttpOnly = IsHttpOnly;
        cookie.SameSite = SameSite;
    }

    internal System.Net.Cookie ToSystemNetCookie()
    {
        var cookie = new System.Net.Cookie(Name, Value, Path, Domain.TrimStart('.'))
        {
            Secure = IsSecure,
            HttpOnly = IsHttpOnly
        };
        return cookie;
    }
}

internal interface IBrowserCookie
{
    string Name { get; }
    string Value { get; }
    string Domain { get; }
    string Path { get; }
    DateTime Expires { get; set; }
    bool IsSecure { get; set; }
    bool IsHttpOnly { get; set; }
    CoreWebView2CookieSameSiteKind SameSite { get; set; }
}

internal sealed class CoreWebView2CookieAdapter(CoreWebView2Cookie cookie) : IBrowserCookie
{
    public string Name => cookie.Name;
    public string Value => cookie.Value;
    public string Domain => cookie.Domain;
    public string Path => cookie.Path;
    public DateTime Expires { get => cookie.Expires; set => cookie.Expires = value; }
    public bool IsSecure { get => cookie.IsSecure; set => cookie.IsSecure = value; }
    public bool IsHttpOnly { get => cookie.IsHttpOnly; set => cookie.IsHttpOnly = value; }
    public CoreWebView2CookieSameSiteKind SameSite
    {
        get => cookie.SameSite;
        set => cookie.SameSite = value;
    }
}
