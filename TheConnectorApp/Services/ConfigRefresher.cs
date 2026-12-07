namespace TheConnectorApp.Services;

/// <summary>
/// Copies bundled config files to the user config directory when the bundled
/// version is newer or the user copy does not yet exist.
/// </summary>
internal static class ConfigRefresher
{
    private static readonly string[] ConfigNames = ["assetpanda.json", "quickbase.json"];

    /// <summary>Refresh configs using the app's standard paths.</summary>
    internal static void Refresh(string bundledDir, string userDir)
        => Refresh(bundledDir, userDir, ConfigNames);

    /// <summary>Testable overload that accepts explicit file names.</summary>
    internal static void Refresh(string bundledDir, string userDir, string[] fileNames)
    {
        // 2026-06-02: guard the directory create. It was outside the per-file
        // try/catch below, so a locked/permission-denied user profile threw here
        // and propagated up through LoadConfigs, aborting assistant init instead
        // of degrading to bundled defaults.
        try
        {
            Directory.CreateDirectory(userDir);
        }
        catch (Exception ex)
        {
            AssistantLogger.Warn($"Could not create user config dir '{userDir}': {ex.Message}");
            return;
        }

        if (!Directory.Exists(bundledDir)) return;

        foreach (var name in fileNames)
        {
            try
            {
                var source = Path.Combine(bundledDir, name);
                var target = Path.Combine(userDir, name);
                if (File.Exists(source) && (!File.Exists(target) || File.GetLastWriteTimeUtc(source) > File.GetLastWriteTimeUtc(target)))
                {
                    File.Copy(source, target, overwrite: true);
                }
            }
            catch
            {
                // Best-effort: locked file or permission issue should not block other configs
            }
        }
    }
}
