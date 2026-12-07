namespace TheConnectorApp;

public partial class Form1
{
    private void InitializeGearMenu()
    {
        _gearMenu = new ContextMenuStrip();
        _gearMenu.Items.Add("Credentials", null, (_, _) => ShowMode(UiMode.Credentials));
        _gearMenu.Items.Add("RDP Setup", null, (_, _) => ShowMode(UiMode.Rdp));
        _gearMenu.Items.Add("FTP Setup", null, (_, _) => ShowMode(UiMode.Ftp));
        _gearMenu.Items.Add("QB+AP", null, (_, _) => ShowMode(UiMode.QbAp));
        _gearMenu.Items.Add("Copy-Stations", null, (_, _) => ShowMode(UiMode.CopyStations));
        _gearMenu.Items.Add("Other", null, (_, _) => ShowMode(UiMode.Settings));
    }

    private void ExitFromTray()
    {
        _exitingFromTray = true;
        Application.Exit();
    }
}
