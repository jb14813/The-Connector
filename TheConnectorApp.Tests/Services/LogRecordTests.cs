using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class LogRecordTests
{
    private static readonly DateTime Timestamp =
        new(2026, 4, 23, 16, 34, 56, 789, DateTimeKind.Utc);

    [Fact]
    public void ToNdjson_FullRecord_UsesExactSchemaTypesAndReservedKeyProtection()
    {
        var record = new LogRecord
        {
            Timestamp = Timestamp,
            Level = NetLogLevel.Warn,
            Category = NetLogCategory.Tunnel,
            Tab = "a3f9",
            Event = "bind.retry",
            Message = "hello\n\"quoted\"",
            Fields = new Dictionary<string, object?>
            {
                ["ts"] = "forged timestamp",
                ["lvl"] = "forged level",
                ["cat"] = "forged category",
                ["tab"] = "forged tab",
                ["evt"] = "forged event",
                ["msg"] = "forged message",
                ["exType"] = "forged exception type",
                ["exMsg"] = "forged exception",
                ["nothing"] = null,
                ["text"] = "value",
                ["flag"] = true,
                ["count"] = 7,
                ["big"] = 9_000_000_000L,
                ["ratio"] = 1.5d,
                ["single"] = 1.25f,
                ["other"] = DayOfWeek.Monday,
            },
            Exception = new InvalidOperationException("broken"),
        };

        var json = record.ToNdjson();

        Assert.DoesNotContain('\r', json);
        Assert.DoesNotContain('\n', json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var expectedNames = new[]
        {
            "ts", "lvl", "cat", "tab", "evt", "msg",
            "nothing", "text", "flag", "count", "big", "ratio", "single", "other",
            "exType", "exMsg",
        };
        Assert.Equal(
            expectedNames.OrderBy(name => name, StringComparer.Ordinal),
            root.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal("2026-04-23T16:34:56.789Z", root.GetProperty("ts").GetString());
        Assert.Equal("WARN", root.GetProperty("lvl").GetString());
        Assert.Equal("tunnel", root.GetProperty("cat").GetString());
        Assert.Equal("a3f9", root.GetProperty("tab").GetString());
        Assert.Equal("bind.retry", root.GetProperty("evt").GetString());
        Assert.Equal("hello\n\"quoted\"", root.GetProperty("msg").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nothing").ValueKind);
        Assert.Equal("value", root.GetProperty("text").GetString());
        Assert.True(root.GetProperty("flag").GetBoolean());
        Assert.Equal(7, root.GetProperty("count").GetInt32());
        Assert.Equal(9_000_000_000L, root.GetProperty("big").GetInt64());
        Assert.Equal(1.5d, root.GetProperty("ratio").GetDouble());
        Assert.Equal(1.25f, root.GetProperty("single").GetSingle());
        Assert.Equal("Monday", root.GetProperty("other").GetString());
        Assert.Equal("InvalidOperationException", root.GetProperty("exType").GetString());
        Assert.Equal("broken", root.GetProperty("exMsg").GetString());
    }

    [Fact]
    public void ToNdjson_EmptyOptionalValues_OmitsOptionalAndReservedFields()
    {
        var record = new LogRecord
        {
            Timestamp = Timestamp,
            Level = NetLogLevel.Info,
            Category = NetLogCategory.App,
            Tab = null,
            Event = null,
            Message = string.Empty,
            Fields = new Dictionary<string, object?>
            {
                ["tab"] = "forged tab",
                ["msg"] = "forged message",
            },
        };

        using var document = JsonDocument.Parse(record.ToNdjson());
        var root = document.RootElement;
        var propertyNames = root.EnumerateObject().Select(property => property.Name);

        Assert.Equal(
            new[] { "cat", "lvl", "ts" },
            propertyNames.OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal("INFO", root.GetProperty("lvl").GetString());
        Assert.Equal("app", root.GetProperty("cat").GetString());
    }

    [Fact]
    public void ToTaggedText_FullRecord_UsesExactAlignedContract()
    {
        var record = new LogRecord
        {
            Timestamp = new DateTime(2026, 4, 23, 12, 34, 56, 789, DateTimeKind.Unspecified),
            Level = NetLogLevel.Error,
            Category = NetLogCategory.Ccs,
            Tab = "a3f9",
            Event = "probe.failed",
            Message = "retry",
            Fields = new Dictionary<string, object?>
            {
                ["msg"] = "forged message",
                ["attempt"] = 2,
                ["nullable"] = null,
            },
            Exception = new InvalidOperationException("broken"),
        };

        var text = record.ToTaggedText();

        Assert.Equal(
            "2026-04-23 12:34:56.789 [ERROR] [ccs     ] [a3f9] " +
            "probe.failed retry attempt=2 nullable=null :: InvalidOperationException: broken",
            text);
    }

    [Fact]
    public void ToTaggedText_MessageWithoutEvent_UsesDefaultTabAndNoExtraSeparator()
    {
        var record = new LogRecord
        {
            Timestamp = new DateTime(2026, 4, 23, 12, 34, 56, 789, DateTimeKind.Unspecified),
            Level = NetLogLevel.Info,
            Category = NetLogCategory.Ssh,
            Message = "connected",
        };

        Assert.Equal(
            "2026-04-23 12:34:56.789 [INFO ] [ssh     ] [----] connected",
            record.ToTaggedText());
    }

    [Fact]
    public void Serializers_LocalTimestamp_UseInvariantFormatsUnderNonEnglishCulture()
    {
        using var culture = new CultureScope("fi-FI");
        var localTimestamp = new DateTime(2026, 4, 23, 12, 34, 56, 789, DateTimeKind.Local);
        var record = new LogRecord
        {
            Timestamp = localTimestamp,
            Level = NetLogLevel.Info,
            Category = NetLogCategory.App,
        };

        using var document = JsonDocument.Parse(record.ToNdjson());
        var expectedUtc = localTimestamp
            .ToUniversalTime()
            .ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        Assert.Equal(expectedUtc, document.RootElement.GetProperty("ts").GetString());
        Assert.StartsWith(
            "2026-04-23 12:34:56.789 ",
            record.ToTaggedText(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Serializers_MapEveryDeclaredLevelAndCategory()
    {
        var levels = new[]
        {
            (NetLogLevel.Info, "INFO"),
            (NetLogLevel.Warn, "WARN"),
            (NetLogLevel.Error, "ERROR"),
        };
        var categories = new[]
        {
            (NetLogCategory.Ssh, "ssh"),
            (NetLogCategory.Tunnel, "tunnel"),
            (NetLogCategory.Vnc, "vnc"),
            (NetLogCategory.Ccs, "ccs"),
            (NetLogCategory.Ftp, "ftp"),
            (NetLogCategory.Ipc, "ipc"),
            (NetLogCategory.Ping, "ping"),
            (NetLogCategory.App, "app"),
        };

        Assert.Equal(Enum.GetValues<NetLogLevel>(), levels.Select(pair => pair.Item1));
        Assert.Equal(Enum.GetValues<NetLogCategory>(), categories.Select(pair => pair.Item1));

        foreach (var (level, expected) in levels)
        {
            using var document = JsonDocument.Parse(new LogRecord
            {
                Timestamp = Timestamp,
                Level = level,
                Category = NetLogCategory.App,
            }.ToNdjson());
            Assert.Equal(expected, document.RootElement.GetProperty("lvl").GetString());
        }

        foreach (var (category, expected) in categories)
        {
            using var document = JsonDocument.Parse(new LogRecord
            {
                Timestamp = Timestamp,
                Level = NetLogLevel.Info,
                Category = category,
            }.ToNdjson());
            Assert.Equal(expected, document.RootElement.GetProperty("cat").GetString());
        }
    }

    [Fact]
    public void Serializers_UnknownLevelAndCategory_FallBackToInfoAndApp()
    {
        var record = new LogRecord
        {
            Timestamp = Timestamp,
            Level = (NetLogLevel)int.MaxValue,
            Category = (NetLogCategory)int.MaxValue,
        };

        using var document = JsonDocument.Parse(record.ToNdjson());
        Assert.Equal("INFO", document.RootElement.GetProperty("lvl").GetString());
        Assert.Equal("app", document.RootElement.GetProperty("cat").GetString());
        Assert.Contains("[INFO ] [app     ]", record.ToTaggedText());
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;
        private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;

        public CultureScope(string cultureName)
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
