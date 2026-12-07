using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class AssetPandaSessionTests
{
    [Fact]
    public void SetCredentials_NormalizesNullAndDetectsRealChanges()
    {
        using var session = new AssetPandaSession(
            null,
            "unused",
            new AssetPandaConfig());
        Assert.False(session.CredsChanged);

        session.SetCredentials(null, null);

        Assert.False(session.CredsChanged);

        session.SetCredentials("ap-user", "ap-password");

        Assert.True(session.CredsChanged);
    }

    [Theory]
    [InlineData("https://login.assetpanda.com/users/sign_in")]
    [InlineData("https://login.assetpanda.com/login")]
    public void LooksLikeLoginPage_DetectsLoginUrl(string finalUrl)
    {
        Assert.True(AssetPandaSession.LooksLikeLoginPage(finalUrl, string.Empty));
    }

    [Fact]
    public void LooksLikeLoginPage_DetectsAssetPandaSignInForm()
    {
        var html = """
        <html>
          <body>
            <form action="/users/sign_in" method="post">
              <input id="user_email" name="user[email]" type="email">
              <input id="user_password" name="user[password]" type="password">
              <input name="commit" type="submit" value="Sign in">
            </form>
          </body>
        </html>
        """;

        Assert.True(AssetPandaSession.LooksLikeLoginPage("https://login.assetpanda.com/reports", html));
    }

    [Fact]
    public void LooksLikeLoginPage_DetectsRelativeSignInRedirect()
    {
        Assert.True(AssetPandaSession.LooksLikeLoginPage("/users/sign_in", string.Empty));
    }

    [Fact]
    public void LooksLikeLoginPage_DoesNotFlagNormalAssetPage()
    {
        var html = """
        <html>
          <body>
            <main>
              <h1>Entity Report</h1>
              <a href="/locations?search_term=N12345">Locations</a>
            </main>
          </body>
        </html>
        """;

        Assert.False(AssetPandaSession.LooksLikeLoginPage("https://login.assetpanda.com/reports?report_type=entity_report", html));
    }

    [Theory]
    [InlineData("/reports", true)]
    [InlineData("https://app.example.com/reports", true)]
    [InlineData("/users/sign_in", false)]
    [InlineData("https://attacker.example/reports", false)]
    [InlineData("http://login.assetpanda.com/reports", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAuthenticatedRedirect_RequiresAllowedHttpsNonLoginTarget(
        string? locationText,
        bool expected)
    {
        using var session = new AssetPandaSession(
            null,
            "unused",
            new AssetPandaConfig());
        var requestUri = new Uri("https://login.assetpanda.com/reports");
        var location = locationText is null
            ? null
            : new Uri(locationText, UriKind.RelativeOrAbsolute);

        var authenticated = session.IsAuthenticatedRedirect(requestUri, location);

        Assert.Equal(expected, authenticated);
    }

    [Fact]
    public async Task RedirectResponse_ThroughTheProbe_RejectsExternalTarget()
    {
        const string expectedRequestUri = "https://login.assetpanda.com/reports?report_type=entity_report";
        var calls = 0;
        Uri? observedRequestUri = null;
        using var session = new AssetPandaSession(
            null,
            "unused",
            new AssetPandaConfig());
        session.HttpClientFactoryOverride = () => new HttpClient(
            new RedirectHandler(requestUri =>
            {
                calls++;
                observedRequestUri = requestUri;
            }));

        var authenticated = await session.ProbeSessionForTestAsync();

        Assert.False(authenticated);
        Assert.Equal(1, calls);
        Assert.Equal(new Uri(expectedRequestUri), observedRequestUri);
    }

    // A fresh launch must open on a brand-new Asset Panda session. The
    // fingerprint of the session cookies before the clear and after the login
    // tells whether the login really replaced the session or the old one
    // leaked back (a late response of the previous page can re-set it).
    [Fact]
    public void SessionFingerprint_IgnoresCookiesThatAreNotSessionCookies()
    {
        var cookies = new[]
        {
            Cookie("_ga", "tracking", "assetpanda.com"),
            Cookie("locale", "en", "login.assetpanda.com"),
        };

        Assert.Equal(string.Empty, AssetPandaSession.SessionFingerprint(cookies));
    }

    [Fact]
    public void SessionFingerprint_IsStableForTheSameSessionCookies()
    {
        var first = new[]
        {
            Cookie("_assetpanda_session", "abc", "login.assetpanda.com"),
            Cookie("remember_user_token", "r1", "assetpanda.com"),
        };
        var second = new[]
        {
            Cookie("remember_user_token", "r1", "assetpanda.com"),
            Cookie("_assetpanda_session", "abc", "login.assetpanda.com"),
        };

        Assert.Equal(
            AssetPandaSession.SessionFingerprint(first),
            AssetPandaSession.SessionFingerprint(second));
    }

    [Fact]
    public void SessionFingerprint_ChangesWhenTheSessionValueChanges()
    {
        var before = AssetPandaSession.SessionFingerprint(
            new[] { Cookie("_assetpanda_session", "abc", "login.assetpanda.com") });
        var after = AssetPandaSession.SessionFingerprint(
            new[] { Cookie("_assetpanda_session", "xyz", "login.assetpanda.com") });

        Assert.NotEqual(before, after);
    }

    [Theory]
    [InlineData("", "", false)]            // no session either side: nothing leaked
    [InlineData("", "s=new", false)]       // first login of the profile
    [InlineData("s=old", "s=new", false)]  // the login replaced the session
    [InlineData("s=old", "", false)]       // the login failed; not a leak
    [InlineData("s=old", "s=old", true)]   // the old session survived the fresh login
    public void FreshLoginKeptPreviousSession_OnlyWhenTheFingerprintIsUnchanged(
        string before, string after, bool expected)
    {
        Assert.Equal(expected, AssetPandaSession.FreshLoginKeptPreviousSession(before, after));
    }

    private static CookiePayload Cookie(string name, string value, string domain) =>
        new() { Name = name, Value = value, Domain = domain, Path = "/" };

    private sealed class RedirectHandler(Action<Uri?> onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            onRequest(request.RequestUri);
            var response = new HttpResponseMessage(HttpStatusCode.Found)
            {
                RequestMessage = request
            };
            response.Headers.Location = new Uri("https://attacker.example/reports");
            return Task.FromResult(response);
        }
    }
}
