using System.Globalization;
using System.Text;
using System.Text.Json;
using TheConnectorApp.Services;

namespace TheConnectorApp;

internal record SettingsData(
    bool MinimizeToTray,
    bool MapAllDrives,
    List<string> ExtraFolders,
    bool RdpSmartSizing,
    bool RdpClipboard,
    bool RdpAutoReconnect,
    string? RdpResolutionKey,
    bool FtpEnsureTailFolder,
    bool FtpCreateDailyFolders,
    // v6.4.0 unified logging — retention + level caps applied to NetLog writers.
    // MaxSizeMB   : size trigger for rotation (per stream)
    // MaxBackups  : backups kept per primary stream (traffic/messages/app)
    // ErrorBackups: backups kept for errors.log (tee view — larger retention)
    // Level       : min severity ("info" | "warn" | "error"); Error always passes
    int LogMaxSizeMB,
    int LogMaxBackups,
    int LogErrorBackups,
    string? LogLevel,
    // 2026-05-11 (v7.0.16): WAV paths for custom Ready/Trouble chimes.
    // null or empty → slot falls back to SystemSounds.Asterisk / Exclamation.
    string? ReadyChimePath,
    string? TroubleChimePath,
    // v7.3.0 update scheduling (2026-06-09 spec §4.4/§4.8):
    // UpdateCheckOnStartup — gates the every-launch startup check (Settings → Other toggle)
    // DailyUpdateCheck    — gates the once-per-day return-signal check (Settings → Other toggle)
    // LastUpdateCheckDate — local date (ISO yyyy-MM-dd) of the last DEFINITIVE check; null = never
    bool UpdateCheckOnStartup,
    bool DailyUpdateCheck,
    string? LastUpdateCheckDate);

internal static class SettingsStore
{
    private static readonly SettingsStoreFile Production = new(
        AppPaths.SettingsPath,
        AppPaths.LegacySettingsPath);

    public static bool LoadFellBackToDefaults => Production.LoadFellBackToDefaults;
    public static SettingsData Load() => Production.Load();
    public static void Save(SettingsData data) => Production.Save(data);
    public static DateOnly? GetLastUpdateCheckDate() => Production.GetLastUpdateCheckDate();
    public static void SetLastUpdateCheckDate(DateOnly date) => Production.SetLastUpdateCheckDate(date);
    public static void SaveKeepingLastUpdateCheckDate(SettingsData data) =>
        Production.SaveKeepingLastUpdateCheckDate(data);
    public static (string? QuickbaseUsername, string? AssetPandaUsername) CleanLegacyCredentials() =>
        Production.CleanLegacyCredentials();

    internal static SettingsStoreFile CreateFile(string path, string legacyPath) =>
        new(path, legacyPath);
}

internal sealed class SettingsStoreFile
{
    private readonly object _saveLock = new();
    /// <summary>True if Load() returned defaults due to a read error (not a missing file).</summary>
    public bool LoadFellBackToDefaults { get; private set; }
    private static readonly SettingsData Defaults = new(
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
        UpdateCheckOnStartup: true,   // default ON preserves today's every-launch check
        DailyUpdateCheck: true,       // default ON enables the new daily check
        LastUpdateCheckDate: null);   // null = never checked → due

    private readonly string _path;
    private readonly string _legacyPath;

    public SettingsStoreFile(string path, string legacyPath)
    {
        _path = path;
        _legacyPath = legacyPath;
    }

    public SettingsData Load()
    {
        lock (_saveLock)
        {
            try
            {
                // Migrate legacy roaming file to LocalAppData if present.
                if (!File.Exists(_path) && File.Exists(_legacyPath))
                {
                    TryCopyLegacy(_legacyPath, _path);
                }

                if (!File.Exists(_path))
                {
                    // File-absent is a fresh-start state, not an "unreadable" failure.
                    // Clear the latch so a later SaveSettings (after a prior read
                    // failure + file deletion) can actually persist — otherwise the
                    // app can't recreate the config in-session.
                    LoadFellBackToDefaults = false;
                    return Defaults with { ExtraFolders = new List<string>() };
                }

                var json = File.ReadAllText(_path, Encoding.UTF8);
                var data = JsonSerializer.Deserialize<SettingsData>(json);
                if (data is null)
                    throw new JsonException("settings.json root must be an object.");

                LoadFellBackToDefaults = false; // successful load clears the latch
                // SAFETY: SettingsData is a positional record — missing JSON keys
                // deserialize as false/null. Overlay defaults for fields that should
                // default to true so a partial settings.json doesn't silently coerce
                // user-expected defaults off.
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                return data with
                {
                    MinimizeToTray = HasProperty(root, "MinimizeToTray") ? data.MinimizeToTray : Defaults.MinimizeToTray,
                    MapAllDrives = HasProperty(root, "MapAllDrives") ? data.MapAllDrives : Defaults.MapAllDrives,
                    RdpSmartSizing = HasProperty(root, "RdpSmartSizing") ? data.RdpSmartSizing : Defaults.RdpSmartSizing,
                    RdpClipboard = HasProperty(root, "RdpClipboard") ? data.RdpClipboard : Defaults.RdpClipboard,
                    RdpAutoReconnect = HasProperty(root, "RdpAutoReconnect") ? data.RdpAutoReconnect : Defaults.RdpAutoReconnect,
                    ExtraFolders = data.ExtraFolders ?? new List<string>(),
                    RdpResolutionKey = string.IsNullOrWhiteSpace(data.RdpResolutionKey) ? "auto" : data.RdpResolutionKey,
                    // Log retention fields: positional record deserializes missing
                    // keys as 0/null, which would collapse rotation caps to 1 MB /
                    // 1 backup via the Math.Max(1, …) floors in NetLog.ApplyConfig.
                    // Overlay defaults when the key is absent so older settings.json
                    // files keep the documented 10 MB / 20 backup behavior.
                    LogMaxSizeMB = HasProperty(root, "LogMaxSizeMB") ? data.LogMaxSizeMB : Defaults.LogMaxSizeMB,
                    LogMaxBackups = HasProperty(root, "LogMaxBackups") ? data.LogMaxBackups : Defaults.LogMaxBackups,
                    LogErrorBackups = HasProperty(root, "LogErrorBackups") ? data.LogErrorBackups : Defaults.LogErrorBackups,
                    LogLevel = string.IsNullOrWhiteSpace(data.LogLevel) ? Defaults.LogLevel : data.LogLevel,
                    // Default-ON toggles need the same missing-key overlay as
                    // MinimizeToTray — a positional record reads absent bools as false.
                    UpdateCheckOnStartup = HasProperty(root, "UpdateCheckOnStartup") ? data.UpdateCheckOnStartup : Defaults.UpdateCheckOnStartup,
                    DailyUpdateCheck = HasProperty(root, "DailyUpdateCheck") ? data.DailyUpdateCheck : Defaults.DailyUpdateCheck,
                };
            }
            catch (Exception ex)
            {
                AssistantLogger.Error("Failed to load settings", ex);
                LoadFellBackToDefaults = true;
            }

            return Defaults with { ExtraFolders = new List<string>() };
        } // lock
    }

    public void Save(SettingsData data)
    {
        lock (_saveLock)
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var sanitized = data with
            {
                RdpResolutionKey = string.IsNullOrWhiteSpace(data.RdpResolutionKey) ? "auto" : data.RdpResolutionKey,
            };
            var json = JsonSerializer.Serialize(sanitized);
            var tmpPath = _path + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, _path, overwrite: true);
        }
    }

    /// <summary>Parsed LastUpdateCheckDate, or null when never recorded / unparseable.</summary>
    public DateOnly? GetLastUpdateCheckDate()
    {
        // Read-only accessor: returning null on a corrupt settings file is safe — no LoadFellBackToDefaults guard needed (only writers must bail).
        var raw = Load().LastUpdateCheckDate;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Atomically stamps the daily update-check date (load-modify-save under the
    /// existing save lock) without disturbing any other setting. Called from the
    /// scheduler's background thread — Monitor is reentrant so the nested
    /// Load/Save retaking _saveLock is harmless.
    /// </summary>
    public void SetLastUpdateCheckDate(DateOnly date)
    {
        lock (_saveLock)
        {
            var data = Load();
            if (LoadFellBackToDefaults)
            {
                // Mirror SaveSettings' guard: never overwrite a real-but-unreadable
                // config with defaults just to stamp a date.
                AssistantLogger.Warn("SetLastUpdateCheckDate skipped — settings.json unreadable");
                return;
            }
            var stamp = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // Idempotent: relaunches/retries that re-stamp the same day must not
            // rewrite settings.json every time (review: write churn).
            if (string.Equals(data.LastUpdateCheckDate, stamp, StringComparison.Ordinal)) return;
            Save(data with { LastUpdateCheckDate = stamp });
        }
    }

    /// <summary>
    /// UI-path save (review P1): persists the caller's settings but preserves
    /// the on-disk LastUpdateCheckDate ATOMICALLY under the save lock, so a
    /// Form1 save built from cached fields can never roll back a scheduler
    /// stamp that landed in between. Callers pass any placeholder date.
    /// </summary>
    public void SaveKeepingLastUpdateCheckDate(SettingsData data)
    {
        lock (_saveLock)
        {
            var onDisk = Load();
            if (LoadFellBackToDefaults)
            {
                // Mirror SaveSettings' transient-read guard EXACTLY (review P2
                // round 2): never overwrite a real-but-unreadable config —
                // skipping is safe, the next successful save persists the
                // current fields.
                AssistantLogger.Warn("SaveKeepingLastUpdateCheckDate skipped — settings.json unreadable");
                return;
            }
            Save(data with { LastUpdateCheckDate = onDisk.LastUpdateCheckDate });
        }
    }

    /// <summary>
    /// Detects and removes legacy QuickbaseUsername/AssetPandaUsername fields
    /// from settings.json left by older versions. Returns any extracted string
    /// values for logging; the caller does not need to act on them.
    /// </summary>
    public (string? QuickbaseUsername, string? AssetPandaUsername) CleanLegacyCredentials()
    {
        string? qbUser = null;
        string? apUser = null;

        try
        {
            if (!File.Exists(_path))
                return (null, null);

            var raw = File.ReadAllText(_path, Encoding.UTF8);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            bool hasQb = root.TryGetProperty("QuickbaseUsername", out var qbProp);
            bool hasAp = root.TryGetProperty("AssetPandaUsername", out var apProp);

            if (!hasQb && !hasAp)
                return (null, null);

            if (hasQb && qbProp.ValueKind == JsonValueKind.String)
            {
                var val = qbProp.GetString();
                qbUser = string.IsNullOrWhiteSpace(val) ? null : val;
            }
            if (hasAp && apProp.ValueKind == JsonValueKind.String)
            {
                var val = apProp.GetString();
                apUser = string.IsNullOrWhiteSpace(val) ? null : val;
            }

            // Re-save to strip the legacy fields (Load deserializes into the
            // current SettingsData record which no longer has them, then Save
            // writes only the current fields).
            var data = Load();
            if (LoadFellBackToDefaults)
            {
                // Preserve a syntactically valid but type-invalid settings file.
                // Saving the fallback record here would replace recoverable user
                // settings with defaults merely because legacy fields were present.
                AssistantLogger.Warn("Legacy credential cleanup skipped — settings.json unreadable");
                return (qbUser, apUser);
            }
            Save(data);

            AssistantLogger.Info($"Cleaned legacy credential fields from settings.json" +
                (qbUser is not null ? " (QB)" : "") +
                (apUser is not null ? " (AP)" : ""));
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to clean legacy credentials from settings", ex);
        }

        return (qbUser, apUser);
    }

    private static bool HasProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out _);

    private static void TryCopyLegacy(string legacyPath, string targetPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.Copy(legacyPath, targetPath, overwrite: true);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to migrate legacy settings file", ex);
        }
    }
}
