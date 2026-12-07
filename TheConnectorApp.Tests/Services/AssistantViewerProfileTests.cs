using System.Collections.Generic;
using System.Linq;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

// 2026-09-10 (v7.12.0): every visible Asset Panda window shared one WebView2
// profile with the hidden login and with every earlier window, so Asset Panda's
// session state (its remembered search) leaked from one window into the next
// and a new tail/SN opened on the previous result.
public sealed class AssistantViewerProfileTests
{
    [Fact]
    public void AssetPandaWindow_GetsItsOwnPrivateProfile()
    {
        var profile = AssistantViewerProfile.For(AssistantViewerSite.AssetPanda);

        Assert.True(profile.IsPrivate);
        Assert.False(string.IsNullOrEmpty(profile.ProfileName));
    }

    [Fact]
    public void TwoAssetPandaWindows_NeverShareAProfile()
    {
        var first = AssistantViewerProfile.For(AssistantViewerSite.AssetPanda);
        var second = AssistantViewerProfile.For(AssistantViewerSite.AssetPanda);

        Assert.NotEqual(first.ProfileName, second.ProfileName);
    }

    [Fact]
    public void PrivateProfileName_IsAValidWebView2ProfileName()
    {
        var name = AssistantViewerProfile.For(AssistantViewerSite.AssetPanda).ProfileName!;

        // WebView2 profile names allow ASCII letters, digits and a few symbols, 64 chars max.
        Assert.Matches("^[A-Za-z0-9-]+$", name);
        Assert.InRange(name.Length, 1, 64);
    }

    [Fact]
    public void QuickbaseAndFlightAwareWindows_KeepTheSharedProfile()
    {
        foreach (var site in new[] { AssistantViewerSite.Quickbase, AssistantViewerSite.FlightAware })
        {
            var profile = AssistantViewerProfile.For(site);

            Assert.False(profile.IsPrivate, $"{site} window became private");
            Assert.Null(profile.ProfileName);
        }
    }

    [Fact]
    public void PrivateAssetPandaWindow_IsSeededWithEveryAssetPandaCookie_AndNothingElse()
    {
        // The private window starts empty, so it must get every cookie the
        // shared profile would have sent to Asset Panda, including domain-wide
        // and other-subdomain cookies, and nothing from other sites.
        var all = new List<CookiePayload>
        {
            new() { Name = "host-only", Domain = "login.assetpanda.com" },
            new() { Name = "domain-wide", Domain = "assetpanda.com" },
            new() { Name = "leading-dot", Domain = ".assetpanda.com" },
            new() { Name = "other-subdomain", Domain = "api.assetpanda.com" },
            new() { Name = "quickbase", Domain = "your-realm.quickbase.com" },
            new() { Name = "look-alike", Domain = "evil-assetpanda.com" },
            new() { Name = "suffix-trick", Domain = "assetpanda.com.evil.net" },
        };

        var seeded = WebViewSessionBase.SelectCookiesForDomains(all, ["assetpanda.com"]);

        Assert.Equal(
            new[] { "host-only", "domain-wide", "leading-dot", "other-subdomain" },
            seeded.Select(cookie => cookie.Name));
    }

    [Fact]
    public void FreshLaunch_ClearsOnlyAssetPandaCookies()
    {
        // 2026-09-10 (v7.12.2): every Asset Panda launch now starts like the
        // first one after app start, whose profile is wiped: Asset Panda's
        // cookies are cleared and the same login runs again, so the page gets a
        // brand-new session that honours its search. Quickbase's cookies, and
        // any other site's, must never be touched.
        Assert.True(AssetPandaSession.ClearedForFreshLogin("login.assetpanda.com"));
        Assert.True(AssetPandaSession.ClearedForFreshLogin(".assetpanda.com"));
        Assert.True(AssetPandaSession.ClearedForFreshLogin("assetpanda.com"));
        Assert.False(AssetPandaSession.ClearedForFreshLogin("your-realm.quickbase.com"));
        Assert.False(AssetPandaSession.ClearedForFreshLogin("example.com"));
        Assert.False(AssetPandaSession.ClearedForFreshLogin("evil-assetpanda.com"));
        Assert.False(AssetPandaSession.ClearedForFreshLogin(""));
    }

    [Fact]
    public void NoAllowedDomains_SeedsNoCookies()
    {
        var all = new List<CookiePayload> { new() { Name = "session", Domain = "login.assetpanda.com" } };

        Assert.Empty(WebViewSessionBase.SelectCookiesForDomains(all, null));
        Assert.Empty(WebViewSessionBase.SelectCookiesForDomains(all, []));
    }
}
