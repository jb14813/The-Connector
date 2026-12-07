using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class QuickbaseSessionTests : IDisposable
{
    private readonly QuickbaseSession _session;

    public QuickbaseSessionTests()
    {
        var config = new AppConfig
        {
            QuickbaseRealm = "test.quickbase.com",
            LoginPath = "/db/main?a=signin",
            Tables = new List<TableConfig>
            {
                new TableConfig
                {
                    Name = "DPL",
                    DBID = "abc123",
                    ReportID = "42",
                    FilterFieldId = 6,
                    FilterOp = null
                },
                new TableConfig
                {
                    Name = "MXOrder",
                    DBID = "def456",
                    ReportID = "10",
                    FilterFieldId = null,
                    FilterOp = null
                },
                new TableConfig
                {
                    Name = "EVMX",
                    DBID = "ghi789",
                    ReportID = "",
                    FilterFieldId = 8,
                    FilterOp = "EX"
                }
            }
        };
        _session = new QuickbaseSession(null, "C:\\TestData", config);
    }

    public void Dispose()
    {
        _session.Dispose();
    }

    // ── ResolveTable ──────────────────────────────────────────────

    [Fact]
    public void ResolveTable_FindsByExactName()
    {
        var table = _session.ResolveTable("DPL");

        Assert.NotNull(table);
        Assert.Equal("abc123", table!.DBID);
    }

    [Fact]
    public void ResolveTable_CaseInsensitive()
    {
        var table = _session.ResolveTable("dpl");

        Assert.NotNull(table);
        Assert.Equal("DPL", table!.Name);
    }

    [Fact]
    public void ResolveTable_ReturnsNull_ForUnknownKey()
    {
        var table = _session.ResolveTable("NonExistent");

        Assert.Null(table);
    }

    // ── Credentials ───────────────────────────────────────────────

    [Fact]
    public void SetCredentials_NormalizesNullAndDetectsRealChanges()
    {
        Assert.False(_session.CredsChanged);

        _session.SetCredentials(null, null);

        Assert.False(_session.CredsChanged);

        _session.SetCredentials("qb-user", "qb-password");

        Assert.True(_session.CredsChanged);
    }

    // ── BuildQuickbaseUrl ─────────────────────────────────────────

    [Fact]
    public void BuildQuickbaseUrl_NoTail_ReturnsBaseWithReportId()
    {
        var table = _session.ResolveTable("DPL")!;

        var url = _session.BuildQuickbaseUrl(table, "");

        Assert.Equal("https://test.quickbase.com/db/abc123?a=td&qid=42", url);
    }

    [Fact]
    public void BuildQuickbaseUrl_WithTail_AndFilterFieldId_AppliesFilter()
    {
        var table = _session.ResolveTable("DPL")!;

        var url = _session.BuildQuickbaseUrl(table, "N12345");

        Assert.Equal("https://test.quickbase.com/db/abc123?a=td&qid=42&query=%28%7B6.CT.%27N12345%27%7D%29", url);
    }

    [Fact]
    public void BuildQuickbaseUrl_WithTail_NoFilterFieldId_UsesV0()
    {
        var table = _session.ResolveTable("MXOrder")!;

        var url = _session.BuildQuickbaseUrl(table, "N12345");

        Assert.Contains("v0=N12345", url);
        Assert.DoesNotContain("query=", url);
    }

    [Fact]
    public void BuildQuickbaseUrl_NoReportID_SkipsQueryAndUsesFragment()
    {
        var table = _session.ResolveTable("EVMX")!;

        var url = _session.BuildQuickbaseUrl(table, "N99999");

        Assert.DoesNotContain("query=", url);
        Assert.DoesNotContain("qid=", url);
        Assert.Contains("#facetKeyword=N99999", url);
    }

    [Fact]
    public void BuildQuickbaseUrl_DefaultFilterOp_IsCT()
    {
        var table = _session.ResolveTable("DPL")!;

        var url = _session.BuildQuickbaseUrl(table, "N12345");

        var decoded = Uri.UnescapeDataString(url);
        Assert.Contains(".CT.", decoded);
    }

    [Fact]
    public void BuildQuickbaseUrl_NoReportId_OmitsQid()
    {
        var table = _session.ResolveTable("EVMX")!;

        var url = _session.BuildQuickbaseUrl(table, "");

        Assert.Contains("a=td", url);
        Assert.DoesNotContain("qid=", url);
    }

    [Fact]
    public void BuildQuickbaseUrl_SpecialCharsInTail_AreEscaped()
    {
        var table = _session.ResolveTable("MXOrder")!;

        var url = _session.BuildQuickbaseUrl(table, "N 123&45");

        Assert.Contains("v0=N%20123%2645", url);
    }

    [Fact]
    public void BuildQuickbaseUrl_ConfiguredTableId_IsSingleEscapedPathSegment()
    {
        var table = new TableConfig
        {
            Name = "Configured",
            DBID = "abc/def?override=1#fragment",
            ReportID = "42"
        };

        var url = _session.BuildQuickbaseUrl(table, "");

        Assert.Equal(
            "https://test.quickbase.com/db/abc%2Fdef%3Foverride%3D1%23fragment?a=td&qid=42",
            url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void BuildQuickbaseUrl_MissingTableId_IsRejected(string? dbid)
    {
        var table = new TableConfig
        {
            Name = "Configured",
            DBID = dbid!,
            ReportID = "42"
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            _session.BuildQuickbaseUrl(table, ""));

        Assert.Equal("Quickbase table ID is required.", ex.Message);
    }

    [Theory]
    [InlineData("attacker.example")]
    [InlineData("quickbase.com.attacker.example")]
    [InlineData("your-realm.quickbase.com@attacker.example")]
    public void BuildQuickbaseUrl_UntrustedRealm_IsRejected(string realm)
    {
        var config = new AppConfig
        {
            QuickbaseRealm = realm,
            Tables =
            [
                new TableConfig
                {
                    Name = "DPL",
                    DBID = "abc123",
                    ReportID = "42"
                }
            ]
        };
        using var session = new QuickbaseSession(null, "C:\\TestData", config);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            session.BuildQuickbaseUrl(config.Tables[0], "N12345"));

        Assert.Equal("Quickbase URL must use HTTPS and an allowed host.", ex.Message);
    }

    [Theory]
    [InlineData("https://test.quickbase.com/db/main?a=td", true)]
    [InlineData("https://attacker.example/dashboard", false)]
    [InlineData("http://test.quickbase.com/db/main", false)]
    [InlineData("https://other.quickbase.com/db/main", false)]
    [InlineData("https://test.quickbase.com:444/db/main", false)]
    public async Task ProbeSession_FinalResponseMustRemainOnConfiguredHttpsOrigin(
        string finalResponseUri,
        bool expected)
    {
        var calls = 0;
        Uri? observedRequestUri = null;
        _session.HttpClientFactoryOverride = () => new HttpClient(
            new FinalResponseHandler(
                new Uri(finalResponseUri),
                requestUri =>
                {
                    calls++;
                    observedRequestUri = requestUri;
                }));

        var authenticated = await _session.ProbeSessionForTestAsync();

        Assert.Equal(expected, authenticated);
        Assert.Equal(1, calls);
        Assert.Equal(new Uri("https://test.quickbase.com/db/main"), observedRequestUri);
    }

    [Fact]
    public async Task ProbeSession_UntrustedConfiguredRealm_DoesNotEnterHttpBoundary()
    {
        var factoryCalls = 0;
        var config = new AppConfig { QuickbaseRealm = "attacker.example" };
        using var session = new QuickbaseSession(null, "C:\\TestData", config);
        session.HttpClientFactoryOverride = () =>
        {
            factoryCalls++;
            return new HttpClient(new FinalResponseHandler(
                new Uri("https://attacker.example/db/main"),
                _ => { }));
        };

        var authenticated = await session.ProbeSessionForTestAsync();

        Assert.False(authenticated);
        Assert.Equal(0, factoryCalls);
    }

    // ── Domain allowlist tests ────────────────────────────────────

    [Theory]
    [InlineData("your-realm.quickbase.com", true)]
    [InlineData("test.quickbase.com", true)]
    [InlineData("quickbase.com", true)]
    [InlineData("example.com", true)]
    [InlineData("sub.example.com", true)]
    [InlineData("attacker.com", false)]
    [InlineData("evilquickbase.com", false)]
    [InlineData("quickbase.com.evil.com", false)]
    [InlineData("notexample.com", false)]
    [InlineData("", false)]
    public void IsHostAllowed_Quickbase_ValidatesDomains(string host, bool expected)
    {
        var allowed = new[] { "quickbase.com", "example.com", "your-realm.quickbase.com" };
        Assert.Equal(expected, WebViewSessionBase.IsHostAllowed(host, allowed));
    }

    [Theory]
    [InlineData("login.assetpanda.com", true)]
    [InlineData("assetpanda.com", true)]
    [InlineData("example.com", true)]
    [InlineData("app.example.com", true)]
    [InlineData("attacker.com", false)]
    [InlineData("evilassetpanda.com", false)]
    [InlineData("assetpanda.com.evil.com", false)]
    public void IsHostAllowed_AssetPanda_ValidatesDomains(string host, bool expected)
    {
        var allowed = new[] { "assetpanda.com", "example.com" };
        Assert.Equal(expected, WebViewSessionBase.IsHostAllowed(host, allowed));
    }

    private sealed class FinalResponseHandler(
        Uri finalResponseUri,
        Action<Uri?> onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            onRequest(request.RequestUri);
            request.RequestUri = finalResponseUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("<html><main>Quickbase dashboard</main></html>")
            });
        }
    }
}
