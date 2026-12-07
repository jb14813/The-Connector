using System.Text;
using System.Text.Json;
using TheConnectorApp.Services;

namespace TheConnectorApp;

internal record PathsData(
    string? CsvPath,
    string? InstallerPath,
    string? FtpLocalPath,
    string? CcsFtpLocalPath);

internal static class PathsStore
{
    private static readonly PathsStoreFile Production = new(
        AppPaths.PathsConfigPath,
        AppPaths.LegacyPathsConfigPath);

    public static bool LoadFellBackToDefaults => Production.LoadFellBackToDefaults;
    public static PathsData Load() => Production.Load();
    public static void Save(PathsData data) => Production.Save(data);

    internal static PathsStoreFile CreateFile(string path, string legacyPath) =>
        new(path, legacyPath);
}

internal sealed class PathsStoreFile
{
    private readonly object _saveLock = new();
    private static readonly PathsData Defaults = new(null, null, null, null);
    private readonly string _path;
    private readonly string _legacyPath;

    public PathsStoreFile(string path, string legacyPath)
    {
        _path = path;
        _legacyPath = legacyPath;
    }

    public bool LoadFellBackToDefaults { get; private set; }

    public PathsData Load()
    {
        lock (_saveLock)
        {
            try
            {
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
                    return Defaults;
                }

                var json = File.ReadAllText(_path, Encoding.UTF8);
                var data = JsonSerializer.Deserialize<PathsData>(json);
                if (data is null)
                    throw new JsonException("paths.json root must be an object.");

                LoadFellBackToDefaults = false; // successful load clears the latch

                // Legacy compatibility: pre-6.3.0 paths.json used "VncPath"
                // as the update-anchor field. If InstallerPath is empty in
                // the deserialized record, scan the raw JSON for a legacy
                // "VncPath" property and carry it forward. Writes still emit
                // only InstallerPath, so the first Save() after a legacy
                // read migrates the file forward. Without this, users whose
                // paths.json predates the rename would silently lose their
                // update-check anchor until the 5.2.0 installer rewrote it.
                string? installerPath = string.IsNullOrWhiteSpace(data.InstallerPath) ? null : data.InstallerPath;
                if (installerPath is null)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("VncPath", out var legacy)
                            && legacy.ValueKind == JsonValueKind.String)
                        {
                            var legacyValue = legacy.GetString();
                            if (!string.IsNullOrWhiteSpace(legacyValue))
                            {
                                installerPath = legacyValue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Malformed legacy field — log but continue with null.
                        AssistantLogger.Warn($"Failed to read legacy VncPath from paths.json: {ex.Message}");
                    }
                }

                return data with
                {
                    CsvPath = string.IsNullOrWhiteSpace(data.CsvPath) ? null : data.CsvPath,
                    InstallerPath = installerPath,
                    FtpLocalPath = string.IsNullOrWhiteSpace(data.FtpLocalPath) ? null : data.FtpLocalPath,
                    CcsFtpLocalPath = string.IsNullOrWhiteSpace(data.CcsFtpLocalPath) ? null : data.CcsFtpLocalPath,
                };
            }
            catch (Exception ex)
            {
                // Return defaults but do NOT overwrite the file —
                // a corrupted file on disk is recoverable; nulls are not.
                AssistantLogger.Error("Failed to load paths config", ex);
                LoadFellBackToDefaults = true;
            }

            return Defaults;
        } // lock
    }

    public void Save(PathsData data)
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
                CsvPath = string.IsNullOrWhiteSpace(data.CsvPath) ? null : data.CsvPath,
                InstallerPath = string.IsNullOrWhiteSpace(data.InstallerPath) ? null : data.InstallerPath,
                FtpLocalPath = string.IsNullOrWhiteSpace(data.FtpLocalPath) ? null : data.FtpLocalPath,
                CcsFtpLocalPath = string.IsNullOrWhiteSpace(data.CcsFtpLocalPath) ? null : data.CcsFtpLocalPath,
            };

            var json = JsonSerializer.Serialize(sanitized);
            var tmpPath = _path + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, _path, overwrite: true);
        }
    }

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
            AssistantLogger.Error("Failed to migrate legacy paths config", ex);
        }
    }
}
