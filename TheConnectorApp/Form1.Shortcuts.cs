using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    private void CreateDesktopShortcutButton_Click(object? sender, EventArgs e) =>
        HandleCreateShortcut(ShortcutService.GetInstalledExePath, ShortcutService.GetDesktopShortcutPath, "The Connector.exe", "Desktop", "Exe Not Found", "Open the launcher once to install it locally, then try again.");

    private void CreateStartMenuShortcutButton_Click(object? sender, EventArgs e) =>
        HandleCreateShortcut(ShortcutService.GetInstalledExePath, ShortcutService.GetStartMenuShortcutPath, "The Connector.exe", "Start Menu", "Exe Not Found", "Open the launcher once to install it locally, then try again.");

    private void HandleCreateShortcut(Func<string> getExePath, Func<string> getShortcutPath, string exeLabel, string locationLabel, string notFoundTitle, string notFoundHint)
    {
        var targetPath = getExePath();
        if (!File.Exists(targetPath))
        {
            _messagingModule.ShowWarning(notFoundTitle, $"{exeLabel} was not found at:\n{targetPath}\n\n{notFoundHint}");
            return;
        }

        var (ok, msg) = ShortcutService.TryCreateShortcut(targetPath, getShortcutPath(), locationLabel);
        if (ok)
            _messagingModule.ShowInfo("Shortcut Created", msg);
        else
            _messagingModule.ShowError("Shortcut Failed", msg);
    }
}
