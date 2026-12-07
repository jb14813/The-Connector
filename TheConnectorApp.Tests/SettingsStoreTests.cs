using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TheConnectorApp.Tests;

public class SettingsStoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _settingsPath;
    private readonly string _legacySettingsPath;
    private readonly SettingsStoreFile _store;

    public SettingsStoreTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("tc-settings-store-").FullName;
        _settingsPath = Path.Combine(_tempRoot, "current", "settings.json");
        _legacySettingsPath = Path.Combine(_tempRoot, "legacy", "settings.json");
        _store = SettingsStore.CreateFile(_settingsPath, _legacySettingsPath);
    }

    public void Dispose()
    {
        Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void Save_Load_RoundTrip_PreservesAllFields()
    {
        var data = new SettingsData(
            MinimizeToTray: false,
            MapAllDrives: false,
            ExtraFolders: new List<string> { @"C:\Folder1", @"C:\Folder2" },
            RdpSmartSizing: false,
            RdpClipboard: false,
            RdpAutoReconnect: false,
            RdpResolutionKey: "1920x1080",
            FtpEnsureTailFolder: true,
            FtpCreateDailyFolders: true,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: @"C:\Music\bell.wav",
            TroubleChimePath: @"D:\Sounds\alarm.wav",
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null);

        _store.Save(data);
        var loaded = _store.Load();

        Assert.Equal(data.MinimizeToTray, loaded.MinimizeToTray);
        Assert.Equal(data.MapAllDrives, loaded.MapAllDrives);
        Assert.Equal(data.ExtraFolders, loaded.ExtraFolders);
        Assert.Equal(data.RdpSmartSizing, loaded.RdpSmartSizing);
        Assert.Equal(data.RdpClipboard, loaded.RdpClipboard);
        Assert.Equal(data.RdpAutoReconnect, loaded.RdpAutoReconnect);
        Assert.Equal(data.RdpResolutionKey, loaded.RdpResolutionKey);
        Assert.Equal(data.FtpEnsureTailFolder, loaded.FtpEnsureTailFolder);
        Assert.Equal(data.FtpCreateDailyFolders, loaded.FtpCreateDailyFolders);
        Assert.Equal(data.ReadyChimePath, loaded.ReadyChimePath);
        Assert.Equal(data.TroubleChimePath, loaded.TroubleChimePath);
        Assert.Equal(data.UpdateCheckOnStartup, loaded.UpdateCheckOnStartup);
        Assert.Equal(data.DailyUpdateCheck, loaded.DailyUpdateCheck);
        Assert.Equal(data.LastUpdateCheckDate, loaded.LastUpdateCheckDate);
    }

    [Fact]
    public void Load_NoFile_ReturnsDefaults()
    {
        if (File.Exists(_settingsPath))
        {
            File.Delete(_settingsPath);
        }

        var loaded = _store.Load();

        Assert.True(loaded.MinimizeToTray);
        Assert.True(loaded.MapAllDrives);
        Assert.Empty(loaded.ExtraFolders);
        Assert.True(loaded.RdpSmartSizing);
        Assert.True(loaded.RdpClipboard);
        Assert.True(loaded.RdpAutoReconnect);
        Assert.Equal("auto", loaded.RdpResolutionKey);
        Assert.False(loaded.FtpEnsureTailFolder);
        Assert.False(loaded.FtpCreateDailyFolders);
    }

    [Fact]
    public void Load_CurrentMissing_CopiesLegacyFileBeforeReading()
    {
        var legacyJson = """{"MinimizeToTray":false,"RdpResolutionKey":"legacy-resolution"}""";
        Directory.CreateDirectory(Path.GetDirectoryName(_legacySettingsPath)!);
        File.WriteAllText(_legacySettingsPath, legacyJson, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.False(loaded.MinimizeToTray);
        Assert.Equal("legacy-resolution", loaded.RdpResolutionKey);
        Assert.True(File.Exists(_settingsPath));
        Assert.Equal(File.ReadAllBytes(_legacySettingsPath), File.ReadAllBytes(_settingsPath));
    }

    [Fact]
    public void Load_InvalidJson_ReturnsDefaults()
    {
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, "NOT VALID JSON {{{", Encoding.UTF8);

        var loaded = _store.Load();

        Assert.True(loaded.MinimizeToTray);
        Assert.Equal("auto", loaded.RdpResolutionKey);
    }

    [Fact]
    public void Load_WhitespaceStrings_SanitizedToNull()
    {
        var json = JsonSerializer.Serialize(new SettingsData(
            MinimizeToTray: true,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "   ",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null));

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal("auto", loaded.RdpResolutionKey);
    }

    [Fact]
    public void Save_WhitespaceStrings_SanitizedBeforePersist()
    {
        var data = new SettingsData(
            MinimizeToTray: true,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "   ",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null);

        _store.Save(data);

        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        var reloaded = JsonSerializer.Deserialize<SettingsData>(raw);

        Assert.NotNull(reloaded);
        Assert.Equal("auto", reloaded!.RdpResolutionKey);
    }

    [Fact]
    public void Load_PartialJson_OverlaysDefaultTrueFields()
    {
        // A partial settings.json that only has ExtraFolders — all booleans are missing.
        // Without the overlay fix, missing booleans deserialize as false.
        var json = "{\"ExtraFolders\":[],\"FtpEnsureTailFolder\":true}";
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var loaded = _store.Load();

        // Default-true fields must be true even though they're missing from JSON
        Assert.True(loaded.MinimizeToTray);
        Assert.True(loaded.MapAllDrives);
        Assert.True(loaded.RdpSmartSizing);
        Assert.True(loaded.RdpClipboard);
        Assert.True(loaded.RdpAutoReconnect);
        // Explicitly-set fields must be preserved
        Assert.True(loaded.FtpEnsureTailFolder);
        Assert.False(loaded.FtpCreateDailyFolders); // default-false, missing = false
    }

    [Fact]
    public void Load_PartialJson_MissingLogFields_OverlaysDefaults()
    {
        // v6.4.0 added LogMaxSizeMB/LogMaxBackups/LogErrorBackups/LogLevel.
        // An older settings.json won't have them — positional deserialization
        // would collapse all four to 0/null and blow up NetLog.ApplyConfig
        // if we didn't explicitly overlay defaults.
        var json = "{\"ExtraFolders\":[]}";
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal(10, loaded.LogMaxSizeMB);
        Assert.Equal(20, loaded.LogMaxBackups);
        Assert.Equal(50, loaded.LogErrorBackups);
        Assert.Equal("info", loaded.LogLevel);
    }

    [Fact]
    public void Load_ExplicitLogFields_PreservedNotOverlaid()
    {
        var json = "{\"ExtraFolders\":[],\"LogMaxSizeMB\":5,\"LogMaxBackups\":3,\"LogErrorBackups\":10,\"LogLevel\":\"warn\"}";
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal(5, loaded.LogMaxSizeMB);
        Assert.Equal(3, loaded.LogMaxBackups);
        Assert.Equal(10, loaded.LogErrorBackups);
        Assert.Equal("warn", loaded.LogLevel);
    }

    [Fact]
    public void Load_ExplicitFalse_PreservedNotOverlaid()
    {
        // User explicitly set MinimizeToTray to false — overlay must NOT override it
        var json = "{\"MinimizeToTray\":false,\"MapAllDrives\":false,\"ExtraFolders\":[]}";
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.False(loaded.MinimizeToTray); // explicitly false, not overlaid
        Assert.False(loaded.MapAllDrives);   // explicitly false, not overlaid
        // Missing default-true fields still get defaults
        Assert.True(loaded.RdpSmartSizing);
    }

    [Fact]
    public void CleanLegacyCredentials_StripsOldFieldsAndReturnsValues()
    {
        // Write a settings.json that contains the old QB/AP fields (as an older version would).
        var legacy = "{" +
            "\"MinimizeToTray\":true," +
            "\"MapAllDrives\":true," +
            "\"ExtraFolders\":[]," +
            "\"RdpSmartSizing\":true," +
            "\"RdpClipboard\":true," +
            "\"RdpAutoReconnect\":true," +
            "\"RdpResolutionKey\":\"auto\"," +
            "\"QuickbaseUsername\":\"oldqb\"," +
            "\"AssetPandaUsername\":\"oldap\"," +
            "\"FtpEnsureTailFolder\":false," +
            "\"FtpCreateDailyFolders\":false}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, legacy, Encoding.UTF8);

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Equal("oldqb", qb);
        Assert.Equal("oldap", ap);

        // Verify the file no longer contains the old fields.
        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        Assert.DoesNotContain("QuickbaseUsername", raw);
        Assert.DoesNotContain("AssetPandaUsername", raw);

        // Verify other settings survived.
        var loaded = _store.Load();
        Assert.True(loaded.MinimizeToTray);
        Assert.Equal("auto", loaded.RdpResolutionKey);
    }

    [Fact]
    public void CleanLegacyCredentials_UnreadableTypedSettings_PreservesOriginalFile()
    {
        const string json = "{" +
            "\"MinimizeToTray\":true," +
            "\"ExtraFolders\":\"not-an-array\"," +
            "\"QuickbaseUsername\":\"oldqb\"}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);
        var originalBytes = File.ReadAllBytes(_settingsPath);

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Equal("oldqb", qb);
        Assert.Null(ap);
        Assert.True(_store.LoadFellBackToDefaults);
        Assert.Equal(originalBytes, File.ReadAllBytes(_settingsPath));
    }

    [Fact]
    public void CleanLegacyCredentials_NoLegacyFields_ReturnsNull()
    {
        // Save a clean settings file (no legacy fields).
        _store.Save(new SettingsData(
            MinimizeToTray: true,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "auto",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null));

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Null(qb);
        Assert.Null(ap);
    }

    [Fact]
    public void CleanLegacyCredentials_OnlyQbPresent_StripsAndReturnsQbOnly()
    {
        var json = "{" +
            "\"MinimizeToTray\":true," +
            "\"MapAllDrives\":true," +
            "\"ExtraFolders\":[]," +
            "\"RdpSmartSizing\":true," +
            "\"RdpClipboard\":true," +
            "\"RdpAutoReconnect\":true," +
            "\"RdpResolutionKey\":\"auto\"," +
            "\"QuickbaseUsername\":\"onlyqb\"," +
            "\"FtpEnsureTailFolder\":false," +
            "\"FtpCreateDailyFolders\":false}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Equal("onlyqb", qb);
        Assert.Null(ap);

        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        Assert.DoesNotContain("QuickbaseUsername", raw);

        var loaded = _store.Load();
        Assert.True(loaded.MinimizeToTray);
        Assert.Equal("auto", loaded.RdpResolutionKey);
    }

    [Fact]
    public void CleanLegacyCredentials_OnlyApPresent_StripsAndReturnsApOnly()
    {
        var json = "{" +
            "\"MinimizeToTray\":true," +
            "\"MapAllDrives\":true," +
            "\"ExtraFolders\":[]," +
            "\"RdpSmartSizing\":true," +
            "\"RdpClipboard\":true," +
            "\"RdpAutoReconnect\":true," +
            "\"RdpResolutionKey\":\"auto\"," +
            "\"AssetPandaUsername\":\"onlyap\"," +
            "\"FtpEnsureTailFolder\":false," +
            "\"FtpCreateDailyFolders\":false}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Null(qb);
        Assert.Equal("onlyap", ap);

        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        Assert.DoesNotContain("AssetPandaUsername", raw);
    }

    [Fact]
    public void CleanLegacyCredentials_NullJsonValues_StripsFieldsReturnsNull()
    {
        var json = "{" +
            "\"MinimizeToTray\":true," +
            "\"MapAllDrives\":true," +
            "\"ExtraFolders\":[]," +
            "\"RdpSmartSizing\":true," +
            "\"RdpClipboard\":true," +
            "\"RdpAutoReconnect\":true," +
            "\"RdpResolutionKey\":\"auto\"," +
            "\"QuickbaseUsername\":null," +
            "\"AssetPandaUsername\":null," +
            "\"FtpEnsureTailFolder\":false," +
            "\"FtpCreateDailyFolders\":false}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Null(qb);
        Assert.Null(ap);

        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        Assert.DoesNotContain("QuickbaseUsername", raw);
        Assert.DoesNotContain("AssetPandaUsername", raw);
    }

    [Fact]
    public void CleanLegacyCredentials_WhitespaceAndEmpty_StripsFieldsReturnsNull()
    {
        var json = "{" +
            "\"MinimizeToTray\":true," +
            "\"MapAllDrives\":true," +
            "\"ExtraFolders\":[]," +
            "\"RdpSmartSizing\":true," +
            "\"RdpClipboard\":true," +
            "\"RdpAutoReconnect\":true," +
            "\"RdpResolutionKey\":\"auto\"," +
            "\"QuickbaseUsername\":\"   \"," +
            "\"AssetPandaUsername\":\"\"," +
            "\"FtpEnsureTailFolder\":false," +
            "\"FtpCreateDailyFolders\":false}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        var (qb, ap) = _store.CleanLegacyCredentials();

        Assert.Null(qb);
        Assert.Null(ap);

        var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
        Assert.DoesNotContain("QuickbaseUsername", raw);
        Assert.DoesNotContain("AssetPandaUsername", raw);
    }

    [Fact]
    public void CleanLegacyCredentials_Idempotent_SecondCallIsNoOp()
    {
        var json = "{" +
            "\"MinimizeToTray\":true," +
            "\"MapAllDrives\":true," +
            "\"ExtraFolders\":[]," +
            "\"RdpSmartSizing\":true," +
            "\"RdpClipboard\":true," +
            "\"RdpAutoReconnect\":true," +
            "\"RdpResolutionKey\":\"auto\"," +
            "\"QuickbaseUsername\":\"testqb\"," +
            "\"AssetPandaUsername\":\"testap\"," +
            "\"FtpEnsureTailFolder\":false," +
            "\"FtpCreateDailyFolders\":false}";

        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);

        // First call strips fields and returns values.
        var (qb1, ap1) = _store.CleanLegacyCredentials();
        Assert.Equal("testqb", qb1);
        Assert.Equal("testap", ap1);

        var afterFirst = File.ReadAllText(_settingsPath, Encoding.UTF8);

        // Second call is a no-op.
        var (qb2, ap2) = _store.CleanLegacyCredentials();
        Assert.Null(qb2);
        Assert.Null(ap2);

        var afterSecond = File.ReadAllText(_settingsPath, Encoding.UTF8);
        Assert.Equal(afterFirst, afterSecond);
    }

    [Fact]
    public void Load_FileAbsentAfterPriorFailure_ClearsFallbackLatch()
    {
        // Reproduce the pre-6.3.4 scenario:
        //   1) corrupt settings.json causes Load to set LoadFellBackToDefaults=true
        //   2) file gets deleted (by user cleanup, an external tool, etc.)
        //   3) next Load should treat "no file" as a fresh-start state and
        //      clear the latch so subsequent Save calls can actually persist.
        //      Pre-fix, the latch stayed true and Save would refuse.
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, "NOT VALID JSON {{{", Encoding.UTF8);

        _store.Load();
        Assert.True(_store.LoadFellBackToDefaults);

        File.Delete(_settingsPath);

        _store.Load();
        Assert.False(_store.LoadFellBackToDefaults);
    }

    [Fact]
    public void SetLastUpdateCheckDate_JsonNull_PreservesOriginalFile()
    {
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, "null", Encoding.UTF8);
        var originalBytes = File.ReadAllBytes(_settingsPath);

        _store.SetLastUpdateCheckDate(new DateOnly(2026, 8, 14));

        Assert.True(_store.LoadFellBackToDefaults);
        Assert.Equal(originalBytes, File.ReadAllBytes(_settingsPath));
    }

    [Fact]
    public void Load_OlderSettingsWithoutChimePaths_DeserializesAsNull()
    {
        // Older settings file shape — no Ready/Trouble chime keys.
        // The fixture writes this older shape to its isolated current path.
        var olderJson = """
        {
          "MinimizeToTray": true,
          "MapAllDrives": false,
          "ExtraFolders": [],
          "RdpSmartSizing": true,
          "RdpClipboard": true,
          "RdpAutoReconnect": false,
          "RdpResolutionKey": null,
          "FtpEnsureTailFolder": false,
          "FtpCreateDailyFolders": false,
          "LogMaxSizeMB": 5,
          "LogMaxBackups": 3,
          "LogErrorBackups": 5,
          "LogLevel": "info"
        }
        """;
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, olderJson, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Null(loaded.ReadyChimePath);
        Assert.Null(loaded.TroubleChimePath);
    }

    [Fact]
    public void SaveLoadRoundtrip_PreservesBothChimePaths()
    {
        var original = new SettingsData(
            MinimizeToTray: false,
            MapAllDrives: false,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: false,
            RdpClipboard: false,
            RdpAutoReconnect: false,
            RdpResolutionKey: null,
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 5,
            LogMaxBackups: 3,
            LogErrorBackups: 5,
            LogLevel: "info",
            ReadyChimePath: @"C:\Music\bell.wav",
            TroubleChimePath: @"D:\Sounds\alarm.wav",
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null);

        _store.Save(original);
        var loaded = _store.Load();

        Assert.Equal(@"C:\Music\bell.wav", loaded.ReadyChimePath);
        Assert.Equal(@"D:\Sounds\alarm.wav", loaded.TroubleChimePath);
    }

    [Fact]
    public void SaveLoadRoundtrip_NullChimePaths_RemainNull()
    {
        var original = new SettingsData(
            MinimizeToTray: true,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: false,
            RdpResolutionKey: null,
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 5,
            LogMaxBackups: 3,
            LogErrorBackups: 5,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null);

        _store.Save(original);
        var loaded = _store.Load();

        Assert.Null(loaded.ReadyChimePath);
        Assert.Null(loaded.TroubleChimePath);
    }

    // ── v7.3.0 update-check fields (2026-06-09 spec §4.4/§4.8) ────────────

    // Round-trips the three new fields through Save/Load.
    [Fact]
    public void UpdateCheckFields_RoundTrip()
    {
        _store.Save(new SettingsData(
            MinimizeToTray: true,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "auto",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: false,
            DailyUpdateCheck: false,
            LastUpdateCheckDate: "2026-06-09"));
        var loaded = _store.Load();
        Assert.False(loaded.UpdateCheckOnStartup);
        Assert.False(loaded.DailyUpdateCheck);
        Assert.Equal("2026-06-09", loaded.LastUpdateCheckDate);
    }

    // An old-format settings.json without the new keys must read as ON —
    // positional records deserialize missing bools as false, so the
    // HasProperty overlay (same mechanism as MinimizeToTray) is load-bearing.
    [Fact]
    public void UpdateCheckFields_MissingKeys_DefaultOn()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, "{\"MinimizeToTray\":false}", Encoding.UTF8);
        var loaded = _store.Load();
        Assert.True(loaded.UpdateCheckOnStartup);
        Assert.True(loaded.DailyUpdateCheck);
        Assert.Null(loaded.LastUpdateCheckDate);
    }

    // The scheduler's background write must stamp ONLY the date.
    [Fact]
    public void SetLastUpdateCheckDate_StampsDate_PreservesOtherFields()
    {
        _store.Save(new SettingsData(
            MinimizeToTray: false,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "auto",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null));
        _store.SetLastUpdateCheckDate(new DateOnly(2026, 6, 9));
        var loaded = _store.Load();
        Assert.Equal("2026-06-09", loaded.LastUpdateCheckDate);
        Assert.False(loaded.MinimizeToTray); // untouched by the stamp
    }

    // Parsed accessor: null when never recorded, DateOnly after a stamp.
    [Fact]
    public void GetLastUpdateCheckDate_NullWhenAbsent_ParsesAfterStamp()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, "{}", Encoding.UTF8);
        Assert.Null(_store.GetLastUpdateCheckDate());
        _store.SetLastUpdateCheckDate(new DateOnly(2026, 6, 9));
        Assert.Equal(new DateOnly(2026, 6, 9), _store.GetLastUpdateCheckDate());
    }

    // Review P1: a UI save built from cached Form1 fields must never roll back
    // a scheduler stamp that landed after those fields were read — that would
    // break once-per-day and could re-prompt the installer the same day.
    [Fact]
    public void SaveKeepingLastUpdateCheckDate_PreservesSchedulerStamp()
    {
        // No settings file yet: SetLastUpdateCheckDate creates it from defaults (missing file is fresh-start, not unreadable).
        _store.SetLastUpdateCheckDate(new DateOnly(2026, 6, 9)); // scheduler stamped today
        _store.SaveKeepingLastUpdateCheckDate(new SettingsData(  // UI save carries a stale null
            MinimizeToTray: false,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "auto",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: null));
        var loaded = _store.Load();
        Assert.Equal("2026-06-09", loaded.LastUpdateCheckDate); // stamp survived the UI save
        Assert.False(loaded.MinimizeToTray);                    // UI fields landed
    }

    // Round-2 review: the unreadable-config bailout must mirror SaveSettings —
    // a corrupt-but-real settings.json is never overwritten by the merge-save.
    [Fact]
    public void SaveKeepingLastUpdateCheckDate_UnreadableSettings_DoesNotSave()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, "{ not valid json", Encoding.UTF8);
        _store.SaveKeepingLastUpdateCheckDate(new SettingsData(
            MinimizeToTray: false,
            MapAllDrives: true,
            ExtraFolders: new List<string>(),
            RdpSmartSizing: true,
            RdpClipboard: true,
            RdpAutoReconnect: true,
            RdpResolutionKey: "auto",
            FtpEnsureTailFolder: false,
            FtpCreateDailyFolders: false,
            LogMaxSizeMB: 10,
            LogMaxBackups: 20,
            LogErrorBackups: 50,
            LogLevel: "info",
            ReadyChimePath: null,
            TroubleChimePath: null,
            UpdateCheckOnStartup: true,
            DailyUpdateCheck: true,
            LastUpdateCheckDate: "2026-06-09"));
        // The corrupt file must be byte-identical — the helper bailed before Save.
        Assert.Equal("{ not valid json", File.ReadAllText(_settingsPath, Encoding.UTF8));
    }
}
