using TheConnectorApp.Services;
using TheConnectorApp.Modules;

namespace TheConnectorApp;

public partial class Form1
{
    private async void CcsRebootButton_Click(object? sender, EventArgs e)
    {
        try
        {
            var cs = ActiveContext.CurrentState;
            if (!cs.SshConnected || !cs.CcsSftpAvailable)
            {
                _messagingModule.ShowInfo("CCS Unavailable", "CCS is not reachable over SSH right now.");
                return;
            }

            var ccsUser = ccsUsernameBox.Text.Trim();
            var ccsPass = ccsPasswordBox.Text;
            if (string.IsNullOrWhiteSpace(ccsUser) || string.IsNullOrWhiteSpace(ccsPass))
            {
                _messagingModule.ShowInfo("CCS Credentials Required", "Enter CCS credentials before running CCS-Reboot.");
                return;
            }

            await ActiveContext.RunCcsCommand(ccsUser, ccsPass, "shutdown -r now",
                "CCS reboot command failed", "CCS Reboot Failed", useSudo: false);
        }
        catch (Exception ex) { AssistantLogger.Error("CCS reboot failed", ex); _messagingModule.ShowError("CCS Reboot Error", ex.Message); }
        finally { UpdateSessionButtons(); }
    }

    private async void SfcsRebootButton_Click(object? sender, EventArgs e)
    {
        try
        {
            if (!RequireConnection("running SFCS-Reboot")) return;
            var pass = passwordBox.Text;
            if (string.IsNullOrWhiteSpace(pass))
            {
                _messagingModule.ShowInfo("Credentials Required", "Enter SSH credentials before running SFCS-Reboot.");
                return;
            }

            await ActiveContext.RunMainCommand(RemoteCommandKind.SfcsRestart,
                pass, "systemctl restart sfcs.service",
                "SFCS reboot command failed", "SFCS Reboot Failed");
        }
        catch (Exception ex) { AssistantLogger.Error("SFCS reboot failed", ex); _messagingModule.ShowError("SFCS Reboot Error", ex.Message); }
        finally { UpdateSessionButtons(); }
    }

    private async void ShutdownButton_Click(object? sender, EventArgs e)
    {
        try
        {
            if (!RequireConnection("running Shutdown")) return;
            var pass = passwordBox.Text;
            if (string.IsNullOrWhiteSpace(pass))
            {
                _messagingModule.ShowInfo("Credentials Required", "Enter SSH credentials before running Shutdown.");
                return;
            }

            await ActiveContext.RunMainCommand(RemoteCommandKind.Shutdown,
                pass, "shutdown now", "Shutdown command failed", "Shutdown Failed");
        }
        catch (Exception ex) { AssistantLogger.Error("Shutdown failed", ex); _messagingModule.ShowError("Shutdown Error", ex.Message); }
        finally { UpdateSessionButtons(); }
    }

    private async void RebootButton_Click(object? sender, EventArgs e)
    {
        try
        {
            if (!RequireConnection("running Reboot")) return;
            var pass = passwordBox.Text;
            if (string.IsNullOrWhiteSpace(pass))
            {
                _messagingModule.ShowInfo("Credentials Required", "Enter SSH credentials before running Reboot.");
                return;
            }

            await ActiveContext.RunMainCommand(RemoteCommandKind.Restart,
                pass, "shutdown -r now", "Reboot command failed", "Reboot Failed");
        }
        catch (Exception ex) { AssistantLogger.Error("Reboot failed", ex); _messagingModule.ShowError("Reboot Error", ex.Message); }
        finally { UpdateSessionButtons(); }
    }
}
