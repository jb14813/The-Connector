namespace TheConnectorApp.Services;

/// <summary>
/// Static helpers for FTP local-folder validation and per-tail folder preparation.
/// </summary>
internal static class FtpLauncher
{
    private static readonly char[] InvalidPathChars = Path.GetInvalidFileNameChars();

    // ------------------------------------------------------------------
    //  Path helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Validates that the given FTP local directory path exists.
    /// Returns the path when valid, or null otherwise.
    /// </summary>
    internal static string? GetLocalPathIfExists(string? path, string label, out string? warning)
    {
        return LocalPathService.GetLocalPathIfExists(path, label, out warning);
    }

    /// <summary>
    /// Replaces invalid file-name characters in <paramref name="value"/> with underscores.
    /// Returns <paramref name="fallback"/> when the result would be blank.
    /// </summary>
    internal static string SanitizePathSegment(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var chars = value.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (InvalidPathChars.Contains(chars[i]))
            {
                chars[i] = '_';
            }
        }

        // Win32 ignores trailing spaces and periods in path components. Strip
        // them here so a displayed tail such as "TAIL." cannot silently share
        // the "TAIL" directory, and an all-dot value cannot resolve to the
        // configured base folder instead of an isolated tail folder.
        var sanitized = new string(chars).Trim().TrimEnd(' ', '.');
        if (sanitized is "." or ".." || string.IsNullOrWhiteSpace(sanitized))
            return fallback;

        // Reject Windows reserved device names (CON, PRN, AUX, NUL, COM1-9, LPT1-9)
        var stem = sanitized.Split('.')[0];
        if (IsReservedDeviceName(stem))
            return $"_{sanitized}";
        return sanitized;
    }

    private static bool IsReservedDeviceName(string name)
    {
        var upper = name.ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL"
            || (upper.Length == 4
                && upper[3] >= '1' && upper[3] <= '9'
                && upper[..3] is "COM" or "LPT");
    }

    /// <summary>
    /// Builds a local folder path under <paramref name="basePath"/>, optionally appending
    /// a sanitised tail name and/or a daily-dated subfolder, then creates the directory.
    /// </summary>
    internal static string? PrepareFtpLocalPathForTail(
        string basePath,
        string? tail,
        bool ensureTailFolder,
        bool createDailyFolders,
        out string? error)
    {
        return LocalPathService.PrepareLocalPathForTail(basePath, tail, ensureTailFolder, createDailyFolders, out error);
    }

}
