namespace TheConnectorApp.Services;

/// <summary>
/// Creates desktop and Start Menu .lnk shortcuts for The Connector
/// using the WScript.Shell COM object.
/// </summary>
internal static class ShortcutService
{
    // ── Path helpers ────────────────────────────────────────────────────

    internal static string GetInstalledExePath() =>
        Path.Combine(AppPaths.LocalDataRoot, "App", "TheConnector.exe");

    internal static string GetDesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "The Connector.lnk");

    internal static string GetStartMenuShortcutPath()
    {
        var startMenu = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        return Path.Combine(startMenu, "Programs", "The Connector", "The Connector.lnk");
    }

    // ── Core shortcut creation ──────────────────────────────────────────

    /// <summary>
    /// Attempts to create a .lnk shortcut at <paramref name="shortcutPath"/> pointing to
    /// <paramref name="targetPath"/>. Returns a tuple indicating success and a user-facing message.
    /// </summary>
    internal static (bool Success, string Message) TryCreateShortcut(string targetPath, string shortcutPath, string displayName)
    {
        try
        {
            var shortcutDir = Path.GetDirectoryName(shortcutPath);
            if (string.IsNullOrWhiteSpace(shortcutDir))
            {
                return (false, "Could not resolve shortcut directory.");
            }

            Directory.CreateDirectory(shortcutDir);

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return (false, "WScript.Shell is not available on this system.");
            }

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return (false, "Could not create shell instance.");
            }

            try
            {
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                try
                {
                    shortcut.TargetPath = targetPath;
                    shortcut.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? AppPaths.LocalDataRoot;
                    shortcut.IconLocation = targetPath;
                    shortcut.Save();
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut);
                }
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }

            return (true, $"{displayName} shortcut created.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not create the {displayName} shortcut:\n{ex.Message}");
        }
    }
}
