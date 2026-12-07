using System.Globalization;

namespace TheConnectorApp.Services;

/// <summary>
/// Shared local-path preparation logic used by FtpModule.
/// </summary>
internal static class LocalPathService
{
    /// <summary>
    /// Returns the local path if it exists, or null + warning message if not.
    /// </summary>
    public static string? GetLocalPathIfExists(string? configuredPath, string label, out string? warning)
    {
        warning = null;

        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return null;
        }

        if (Directory.Exists(configuredPath))
        {
            return configuredPath;
        }

        warning = $"Configured {label} local folder was not found:\n{configuredPath}";
        return null;
    }

    /// <summary>
    /// Prepares a local path with optional tail subfolder and daily folder.
    /// </summary>
    public static string? PrepareLocalPathForTail(
        string basePath, string? tail,
        bool ensureTailFolder, bool createDailyFolders,
        out string? error)
    {
        error = null;

        if (!ensureTailFolder && !createDailyFolders)
        {
            return basePath;
        }

        var path = basePath;
        if (ensureTailFolder)
        {
            path = Path.Combine(path, FtpLauncher.SanitizePathSegment(tail, "Tail"));
        }

        if (createDailyFolders)
        {
            path = Path.Combine(path, DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }

        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception ex)
        {
            error = $"Could not prepare the FTP local folder:\n{ex.Message}";
            return null;
        }
    }
}
