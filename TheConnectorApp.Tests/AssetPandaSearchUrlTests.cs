using System;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class AssetPandaSearchUrlTests
{
    // GetAssetSearchUrl only reads _config; no WebView is created by the ctor,
    // so a plain (non-STA) construction is safe. Dispose to release the session.
    private static AssetPandaSession NewSession() =>
        new AssetPandaSession(
            null,
            Path.Combine(Path.GetTempPath(), "tc-ap-search-test"),
            new AssetPandaConfig { BaseUrl = "https://login.assetpanda.com" });

    [Theory]
    [InlineData("http://app.assetpanda.com")]
    [InlineData("https://attacker.example")]
    [InlineData("https://assetpanda.com.attacker.example")]
    [InlineData("app.assetpanda.com")]
    [InlineData("://malformed")]
    public void GetAssetSearchUrl_UntrustedAppBase_IsRejected(string appBaseUrl)
    {
        using var session = new AssetPandaSession(
            null,
            Path.Combine(Path.GetTempPath(), "tc-ap-search-test"),
            new AssetPandaConfig
            {
                BaseUrl = "https://login.assetpanda.com",
                AppBaseUrl = appBaseUrl
            });

        var ex = Assert.Throws<InvalidOperationException>(
            () => session.GetAssetSearchUrl("N12345"));

        Assert.Equal("AssetPanda app URL must use HTTPS and an allowed host.", ex.Message);
    }

    [Fact]
    public void GetAssetSearchUrl_AllowedHttpsAppBase_IsUsed()
    {
        using var session = new AssetPandaSession(
            null,
            Path.Combine(Path.GetTempPath(), "tc-ap-search-test"),
            new AssetPandaConfig
            {
                BaseUrl = "https://login.assetpanda.com",
                AppBaseUrl = "https://app.assetpanda.com"
            });

        var url = session.GetAssetSearchUrl("N12345");

        Assert.Equal(
            "https://app.assetpanda.com/locations?search_term=N12345#linked-changes-log-block",
            url);
    }

    [Theory]
    [InlineData("tail", "N12345", false)]
    [InlineData("serial", "SN-005", false)]
    [InlineData("asset", "31800", true)]
    public void GetAssetSearchUrl_AbsoluteUntrustedSearchPath_IsRejected(
        string destination,
        string identifier,
        bool assetItems)
    {
        const string hostilePath = "https://attacker.example/collect?identifier={tail}";
        var config = new AssetPandaConfig
        {
            BaseUrl = "https://login.assetpanda.com",
            AppBaseUrl = "https://app.assetpanda.com"
        };
        switch (destination)
        {
            case "tail":
                config.SearchPath = hostilePath;
                break;
            case "serial":
                config.SnSearchPath = hostilePath;
                break;
            case "asset":
                config.AssetItemsSearchPath = hostilePath;
                break;
            default:
                throw new InvalidOperationException($"Unknown destination: {destination}");
        }

        using var session = new AssetPandaSession(
            null,
            Path.Combine(Path.GetTempPath(), "tc-ap-search-test"),
            config);

        var ex = Assert.Throws<InvalidOperationException>(
            () => session.GetAssetSearchUrl(identifier, assetItems));

        Assert.Equal("AssetPanda search URL must use HTTPS and an allowed host.", ex.Message);
    }

    [Fact]
    public void GetAssetSearchUrl_AbsoluteAllowedSearchPath_IsUsed()
    {
        using var session = new AssetPandaSession(
            null,
            Path.Combine(Path.GetTempPath(), "tc-ap-search-test"),
            new AssetPandaConfig
            {
                BaseUrl = "https://login.assetpanda.com",
                AppBaseUrl = "https://app.assetpanda.com",
                SearchPath = "https://reports.assetpanda.com/locations?identifier={tail}#results"
            });

        var url = session.GetAssetSearchUrl("N12&3");

        Assert.Equal(
            "https://reports.assetpanda.com/locations?identifier=N12%263#results",
            url);
    }

    [Fact]
    public void GetAssetSearchUrl_SnValue_UsesCaptureSystemsPage()
    {
        using var session = NewSession();

        var url = session.GetAssetSearchUrl("SN-005");

        Assert.Equal("https://login.assetpanda.com/capture_systems?search_term=SN-005", url);
    }

    [Fact]
    public void GetAssetSearchUrl_TailValue_UsesLocationsPageUnchanged()
    {
        using var session = NewSession();

        var url = session.GetAssetSearchUrl("N12345");

        Assert.Equal(
            "https://login.assetpanda.com/locations?search_term=N12345#linked-changes-log-block",
            url);
    }

    [Fact]
    public void GetAssetSearchUrl_LowercaseSnValue_StillUsesCaptureSystems()
    {
        // SN detection uses the canonical IsValidSnSerialString predicate, which
        // is case-insensitive on the "SN-" prefix. A lowercase serial must still
        // route to the capture_systems page, not the locations page.
        using var session = NewSession();

        var url = session.GetAssetSearchUrl("sn-007");

        Assert.Contains("/capture_systems?search_term=sn-007", url);
        Assert.DoesNotContain("/locations", url);
    }

    [Fact]
    public void GetAssetSearchUrl_AssetItemsFlag_UsesAssetItemsPage()
    {
        using var session = NewSession();

        var url = session.GetAssetSearchUrl("31800", assetItems: true);

        Assert.Equal("https://login.assetpanda.com/asset_items?search_term=31800", url);
    }

    [Fact]
    public void GetAssetSearchUrl_SnValue_NoFlag_StillCaptureSystems()
    {
        using var session = NewSession();

        var url = session.GetAssetSearchUrl("SN-005", assetItems: false);

        Assert.Equal("https://login.assetpanda.com/capture_systems?search_term=SN-005", url);
    }

    [Fact]
    public void GetAssetSearchUrl_TailValue_NoFlag_StillLocations()
    {
        using var session = NewSession();

        var url = session.GetAssetSearchUrl("N12345", assetItems: false);

        Assert.Equal(
            "https://login.assetpanda.com/locations?search_term=N12345#linked-changes-log-block",
            url);
    }
}
