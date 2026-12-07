using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    private async void FtpButton_Click(object? sender, EventArgs e)
    {
        ftpButton.Enabled = false;
        try
        {
            // 2026-05-08: Override-aware — see Form1.cs:690 migration.
            var selectedItem = _currentTailEntry;
            if (selectedItem is null)
            {
                _messagingModule.ShowInfo("Tail Required", "Select a tail number first.");
                return;
            }
            // Override-aware: read the validated IP from the active context,
            // matching what LaunchFtp will actually connect to.
            var targetIp = ActiveContext.TargetIp;
            if (string.IsNullOrWhiteSpace(targetIp))
            {
                _messagingModule.ShowError("Missing IP", "No IP for that tail.");
                return;
            }
            if (!RequireConnection("opening FTP")) return;

            var user = usernameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(user))
            {
                _messagingModule.ShowInfo("Username Required", "Enter an SSH username.");
                return;
            }
            var password = passwordBox.Text;
            if (string.IsNullOrWhiteSpace(password))
            {
                _messagingModule.ShowInfo("Password Required", "Enter an SSH password.");
                return;
            }

            await ActiveContext.LaunchFtp(user, password);
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ftp, ActiveContext.TabSlug, "ui.launch.main.fail",
                "FTP launch failed", ex);
            _messagingModule.ShowError("FTP Launch Failed", ex.Message);
        }
        finally
        {
            UpdateSessionButtons();
        }
    }

    private async void CcsFtpButton_Click(object? sender, EventArgs e)
    {
        ccsFtpButton.Enabled = false;
        try
        {
            var ccsUser = ccsUsernameBox.Text.Trim();
            var ccsPass = ccsPasswordBox.Text;
            if (string.IsNullOrWhiteSpace(ccsUser) || string.IsNullOrWhiteSpace(ccsPass))
            {
                _messagingModule.ShowInfo("CCS Credentials Required", "Enter CCS credentials before opening CCS-FTP.");
                return;
            }
            PersistCcsCredentials();

            await ActiveContext.LaunchCcsFtp(ccsUser, ccsPass);
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ftp, ActiveContext.TabSlug, "ui.launch.ccs.fail",
                "CCS-FTP failed", ex);
            _messagingModule.ShowError("CCS-FTP Error", ex.Message);
        }
        finally
        {
            UpdateSessionButtons();
        }
    }
}
