using TheConnectorApp.CopyStations;
using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    private async void StartSshFlow()
    {
        try
        {
            // Guard the IP the operation will actually use (override-aware,
            // post-validation) — not the raw CSV value on selectedItem.
            var targetIp = ActiveContext.TargetIp;
            if (string.IsNullOrWhiteSpace(targetIp))
            {
                _messagingModule.ShowError("Missing IP", "No IP for that tail.");
                return;
            }

            // 2026-09-09 (v7.10.0): a Copy tab connects with the Copy Station
            // login (the same one VNC uses) and never writes the aircraft Main
            // credential.
            if (ActiveTabIsCopy)
            {
                var copySsh = CopyStationLaunchPolicy.SshCredentials(CurrentCopyStationCredentials());
                if (copySsh is null)
                {
                    _messagingModule.ShowInfo(
                        "Copy Station Credentials Required",
                        "Enter the Copy Station username and password on the Copy-Stations page first.");
                    return;
                }

                UpdateSelectionLock();
                await ActiveContext.RequestConnect(copySsh.Value.User, copySsh.Value.Password);
                UpdateSelectionLock();
                return;
            }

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

            try { CredentialStore.SaveMain(user, password); }
            catch (Exception ex) { AssistantLogger.Error("SSH credential save failed", ex); _messagingModule.ShowError("Credential Save Failed", $"Could not save credential: {ex.Message}"); }

            UpdateSelectionLock();
            await ActiveContext.RequestConnect(user, password);
            UpdateSelectionLock();
        }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ssh, ActiveContext.TabSlug, "ui.connect.flow.fail",
                "SSH connect flow failed", ex);
            _messagingModule.ShowError("Connection Error", ex.Message);
        }
    }

    private void StopSshSession()
    {
        ActiveContext.RequestDisconnect();
    }
}
