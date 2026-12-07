using System;
using Microsoft.Web.WebView2.Core;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class CookiePayloadTests
{
    [Fact]
    public void BrowserCookieRoundTrip_PreservesSecurityAndPersistentExpiry()
    {
        var persistentExpiry = new DateTime(2030, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        var source = new TestBrowserCookie
        {
            Name = "session",
            Value = "secret",
            Domain = ".quickbase.com",
            Path = "/db",
            Expires = persistentExpiry,
            IsSecure = true,
            IsHttpOnly = true,
            SameSite = CoreWebView2CookieSameSiteKind.Strict
        };
        var payload = CookiePayload.FromBrowserCookie(source, "fallback.example");
        var recreated = new TestBrowserCookie();

        payload.ApplyToBrowserCookie(
            recreated,
            new DateTime(2040, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var cookie = payload.ToSystemNetCookie();

        Assert.Equal("session", cookie.Name);
        Assert.Equal("secret", cookie.Value);
        Assert.Equal("quickbase.com", cookie.Domain);
        Assert.Equal("/db", cookie.Path);
        Assert.True(cookie.Secure);
        Assert.True(cookie.HttpOnly);
        Assert.Equal(persistentExpiry, recreated.Expires);
        Assert.True(recreated.IsSecure);
        Assert.True(recreated.IsHttpOnly);
        Assert.Equal(CoreWebView2CookieSameSiteKind.Strict, recreated.SameSite);
    }

    [Fact]
    public void BrowserCookieRoundTrip_SessionCookieUsesProvidedFallbackExpiry()
    {
        var source = new TestBrowserCookie
        {
            Name = "session",
            Value = "secret",
            Domain = string.Empty,
            Path = string.Empty,
            Expires = DateTime.UnixEpoch,
            SameSite = CoreWebView2CookieSameSiteKind.Lax
        };
        var fallbackExpiry = new DateTime(2040, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var payload = CookiePayload.FromBrowserCookie(source, "fallback.example");
        var recreated = new TestBrowserCookie();

        payload.ApplyToBrowserCookie(recreated, fallbackExpiry);

        Assert.Equal("fallback.example", payload.Domain);
        Assert.Equal("/", payload.Path);
        Assert.Null(payload.Expires);
        Assert.Equal(fallbackExpiry, recreated.Expires);
        Assert.Equal(CoreWebView2CookieSameSiteKind.Lax, recreated.SameSite);
    }

    private sealed class TestBrowserCookie : IBrowserCookie
    {
        public string Name { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public DateTime Expires { get; set; }
        public bool IsSecure { get; set; }
        public bool IsHttpOnly { get; set; }
        public CoreWebView2CookieSameSiteKind SameSite { get; set; }
    }
}
