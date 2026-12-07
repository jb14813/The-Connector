using System.Text.Json;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class AssistantModelsTests
{
    [Fact]
    public void AppConfig_ValidJsonWithTables_DeserializesCorrectly()
    {
        // Arrange
        var json = """
        {
          "QuickbaseRealm": "your-realm.quickbase.com",
          "LoginPath": "/db/main",
          "Tables": [
            {
              "Name": "DPL",
              "DBID": "bpw3pr8m9",
              "ReportID": "126",
              "FilterFieldId": 677,
              "FilterOp": "CT"
            }
          ]
        }
        """;

        // Act
        var config = JsonSerializer.Deserialize<AppConfig>(json);

        // Assert
        Assert.NotNull(config);
        Assert.Equal("your-realm.quickbase.com", config.QuickbaseRealm);
        Assert.Equal("/db/main", config.LoginPath);
        Assert.NotNull(config.Tables);
        Assert.Single(config.Tables);
    }

    [Fact]
    public void AppConfig_MinimalJson_TablesDefaultsToEmptyList()
    {
        // Arrange
        var json = """
        {
          "QuickbaseRealm": "test.quickbase.com"
        }
        """;

        // Act
        var config = JsonSerializer.Deserialize<AppConfig>(json);

        // Assert
        Assert.NotNull(config);
        Assert.Equal("test.quickbase.com", config.QuickbaseRealm);
        Assert.NotNull(config.Tables);
        Assert.Empty(config.Tables);
    }

    [Fact]
    public void AppConfig_JsonWithExtraFields_DoesNotThrow()
    {
        // Arrange
        var json = """
        {
          "QuickbaseRealm": "your-realm.quickbase.com",
          "ExtraField": "ignored",
          "AnotherUnknown": 12345,
          "Tables": []
        }
        """;

        // Act
        var config = JsonSerializer.Deserialize<AppConfig>(json);

        // Assert
        Assert.NotNull(config);
        Assert.Equal("your-realm.quickbase.com", config.QuickbaseRealm);
        Assert.Empty(config.Tables);
    }

    [Fact]
    public void TableConfig_AllPropertiesPopulatedCorrectly()
    {
        // Arrange
        var json = """
        {
          "Name": "DPL",
          "DBID": "bpw3pr8m9",
          "ReportID": "126",
          "FilterFieldId": 677,
          "FilterOp": "CT"
        }
        """;

        // Act
        var tableConfig = JsonSerializer.Deserialize<TableConfig>(json);

        // Assert
        Assert.NotNull(tableConfig);
        Assert.Equal("DPL", tableConfig.Name);
        Assert.Equal("bpw3pr8m9", tableConfig.DBID);
        Assert.Equal("126", tableConfig.ReportID);
        Assert.Equal(677, tableConfig.FilterFieldId);
        Assert.Equal("CT", tableConfig.FilterOp);
    }

    [Fact]
    public void AssetPandaConfig_ValidJson_DeserializesCorrectly()
    {
        // Arrange
        var json = """
        {
          "BaseUrl": "https://login.assetpanda.com",
          "LoginPath": "/login",
          "AppBaseUrl": "https://app.assetpanda.com",
          "SearchPath": "/search"
        }
        """;

        // Act
        var config = JsonSerializer.Deserialize<AssetPandaConfig>(json);

        // Assert
        Assert.NotNull(config);
        Assert.Equal("https://login.assetpanda.com", config.BaseUrl);
        Assert.Equal("/login", config.LoginPath);
        Assert.Equal("https://app.assetpanda.com", config.AppBaseUrl);
        Assert.Equal("/search", config.SearchPath);
    }

    [Fact]
    public void AppConfig_EmptyJsonObject_UsesDefaults()
    {
        // Arrange
        var json = "{}";

        // Act
        var config = JsonSerializer.Deserialize<AppConfig>(json);

        // Assert
        Assert.NotNull(config);
        // QuickbaseRealm should be null or empty if no default is set in the model
        // Tables should default to empty list if initialized in the model
        Assert.NotNull(config.Tables);
    }

    [Fact]
    public void TableConfig_OptionalFieldsCanBeNull()
    {
        // Arrange
        var json = """
        {
          "Name": "Simple Table",
          "DBID": "abc123",
          "ReportID": "1"
        }
        """;

        // Act
        var tableConfig = JsonSerializer.Deserialize<TableConfig>(json);

        // Assert
        Assert.NotNull(tableConfig);
        Assert.Equal("Simple Table", tableConfig.Name);
        Assert.Equal("abc123", tableConfig.DBID);
        Assert.Equal("1", tableConfig.ReportID);
        Assert.Null(tableConfig.FilterFieldId);
        Assert.Null(tableConfig.FilterOp);
    }

    [Fact]
    public void AppConfig_MultipleTablesInArray_AllDeserialized()
    {
        // Arrange
        var json = """
        {
          "QuickbaseRealm": "test.quickbase.com",
          "Tables": [
            {
              "Name": "Table1",
              "DBID": "db1",
              "ReportID": "1"
            },
            {
              "Name": "Table2",
              "DBID": "db2",
              "ReportID": "2",
              "FilterFieldId": 100,
              "FilterOp": "EX"
            }
          ]
        }
        """;

        // Act
        var config = JsonSerializer.Deserialize<AppConfig>(json);

        // Assert
        Assert.NotNull(config);
        Assert.NotNull(config.Tables);
        Assert.Equal(2, config.Tables.Count);
        Assert.Equal("Table1", config.Tables[0].Name);
        Assert.Equal("Table2", config.Tables[1].Name);
        Assert.Null(config.Tables[0].FilterFieldId);
        Assert.Equal(100, config.Tables[1].FilterFieldId);
    }

    [Fact]
    public void AssetPandaConfig_SnSearchPath_DefaultsToCaptureSystems()
    {
        var config = new AssetPandaConfig();

        Assert.Equal("/capture_systems?search_term={tail}", config.SnSearchPath);
    }

    [Fact]
    public void AssetPandaConfig_SnSearchPath_DeserializesFromJson()
    {
        var json = """
        {
          "BaseUrl": "https://login.assetpanda.com",
          "SnSearchPath": "/capture_systems?search_term={tail}"
        }
        """;

        var config = JsonSerializer.Deserialize<AssetPandaConfig>(json);

        Assert.NotNull(config);
        Assert.Equal("/capture_systems?search_term={tail}", config!.SnSearchPath);
    }

    [Fact]
    public void AssetPandaConfig_SnSearchPath_AbsentFromJson_FallsBackToDefault()
    {
        // Existing users' assetpanda.json contains only BaseUrl. SnSearchPath must
        // resolve to the C# default so capture_systems ships without a config edit.
        var json = """
        {
          "BaseUrl": "https://login.assetpanda.com"
        }
        """;

        var config = JsonSerializer.Deserialize<AssetPandaConfig>(json);

        Assert.NotNull(config);
        Assert.Equal("/capture_systems?search_term={tail}", config!.SnSearchPath);
    }

    [Fact]
    public void AssetPandaConfig_AssetItemsSearchPath_DefaultsToAssetItems()
    {
        var config = new AssetPandaConfig();

        Assert.Equal("/asset_items?search_term={tail}", config.AssetItemsSearchPath);
    }

    [Fact]
    public void AssetPandaConfig_AssetItemsSearchPath_DeserializesFromJson()
    {
        var json = """
        {
          "BaseUrl": "https://login.assetpanda.com",
          "AssetItemsSearchPath": "/asset_items?search_term={tail}"
        }
        """;

        var config = JsonSerializer.Deserialize<AssetPandaConfig>(json);

        Assert.NotNull(config);
        Assert.Equal("/asset_items?search_term={tail}", config!.AssetItemsSearchPath);
    }

    [Fact]
    public void AssetPandaConfig_AssetItemsSearchPath_AbsentFromJson_FallsBackToDefault()
    {
        // Existing users' assetpanda.json omits this key; it must resolve to the
        // C# default so asset_items ships without a per-user config edit.
        var json = """
        {
          "BaseUrl": "https://login.assetpanda.com"
        }
        """;

        var config = JsonSerializer.Deserialize<AssetPandaConfig>(json);

        Assert.NotNull(config);
        Assert.Equal("/asset_items?search_term={tail}", config!.AssetItemsSearchPath);
    }

}
