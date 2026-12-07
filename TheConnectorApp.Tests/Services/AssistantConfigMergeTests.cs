using System.Text.Json;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class AssistantConfigMergeTests
{
    [Fact]
    public void MergeQuickbaseConfigs_UserLoginPathOverridesBundledValue()
    {
        var bundled = new AppConfig
        {
            QuickbaseRealm = "bundled.quickbase.test",
            LoginPath = "/bundled-login",
            Tables =
            [
                new TableConfig { Name = "DPL", DBID = "bundled-db", ReportID = "1" }
            ]
        };
        var user = new AppConfig
        {
            QuickbaseRealm = "user.quickbase.test",
            LoginPath = "/user-login",
            Tables =
            [
                new TableConfig { Name = "DPL", DBID = "user-db", ReportID = "2" }
            ]
        };

        var merged = AssistantManager.MergeQuickbaseConfigs(bundled, user);

        Assert.Equal("user.quickbase.test", merged.QuickbaseRealm);
        Assert.Equal("/user-login", merged.LoginPath);
        var table = Assert.Single(merged.Tables);
        Assert.Equal("user-db", table.DBID);
        Assert.Equal("2", table.ReportID);
    }

    [Fact]
    public void MergeQuickbaseConfigs_BlankUserLoginPathKeepsBundledValue()
    {
        var bundled = new AppConfig
        {
            QuickbaseRealm = "bundled.quickbase.test",
            LoginPath = "/bundled-login"
        };
        var user = new AppConfig
        {
            QuickbaseRealm = "user.quickbase.test",
            LoginPath = " "
        };

        var merged = AssistantManager.MergeQuickbaseConfigs(bundled, user);

        Assert.Equal("/bundled-login", merged.LoginPath);
    }

    [Fact]
    public void MergeQuickbaseConfigs_OmittedUserEndpointsKeepBundledValues()
    {
        var bundled = new AppConfig
        {
            QuickbaseRealm = "bundled.quickbase.test",
            LoginPath = "/bundled-login"
        };
        var user = JsonSerializer.Deserialize<AppConfig>("""
            {
              "Tables": []
            }
            """)!;

        var merged = AssistantManager.MergeQuickbaseConfigs(bundled, user);

        Assert.Equal("bundled.quickbase.test", merged.QuickbaseRealm);
        Assert.Equal("/bundled-login", merged.LoginPath);
    }
}
