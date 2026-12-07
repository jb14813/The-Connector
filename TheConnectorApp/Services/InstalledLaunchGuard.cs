namespace TheConnectorApp.Services;

using System.Diagnostics;

internal static class InstalledLaunchGuard
{
    internal static bool IsInstalledLocation(string? processPath, string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(localAppData)
            || !Path.IsPathFullyQualified(processPath) || !Path.IsPathFullyQualified(localAppData))
            return false;

        try
        {
            var expected = Path.Combine(localAppData, "TheConnector", "App", "TheConnector.exe");
            return string.Equals(Path.GetFullPath(processPath), Path.GetFullPath(expected),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool AllowInstalledLaunch()
    {
        var processPath = Environment.ProcessPath ?? Application.ExecutablePath;
        // Installer.ps1 uses this same per-user destination.
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (IsInstalledLocation(processPath, localAppData)) return true;

        try
        {
            var distribution = Directory.GetParent(Path.GetDirectoryName(processPath)!)
                ?? throw new IOException("Distribution folder not found.");
            var installer = Path.Combine(distribution.FullName, "Installer.exe");
            // Keep the installer unchanged across verification and launch.
            using var guard = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
            ExecutableTrustVerifier.EnsureTrustedAppChildExecutable(installer, "Installer");
            using var launched = Process.Start(new ProcessStartInfo
            {
                FileName = installer,
                WorkingDirectory = distribution.FullName,
                UseShellExecute = true,
            });
            if (launched is null) throw new IOException("Installer did not start.");
        }
        catch
        {
            ShowInstallNotice();
        }
        // A distribution copy must never enter the app's message loop or own
        // its singleton. The installer launches the correctly installed copy.
        return false;
    }

    private static void ShowInstallNotice()
    {
        ApplicationConfiguration.Initialize();
        using var notice = new Form
        {
            Text = "Install The Connector",
            ClientSize = new Size(430, 150),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MaximizeBox = false,
            MinimizeBox = false,
            TopMost = true,
        };
        notice.Controls.Add(new Label
        {
            Text = "The Connector must run from its installed location.\n\n" +
                "Run the signed Installer.exe from the distribution folder.\n" +
                "This message closes automatically in 8 seconds.",
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
        });
        var close = new Button { Text = "Close", Dock = DockStyle.Bottom, Height = 32, DialogResult = DialogResult.OK };
        notice.Controls.Add(close);
        notice.AcceptButton = close;
        notice.CancelButton = close;
        using var timeout = new System.Windows.Forms.Timer { Interval = 8000 };
        timeout.Tick += (_, _) => notice.Close();
        timeout.Start();
        notice.ShowDialog();
    }
}
