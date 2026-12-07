using TheConnectorApp.Modules;
using TheConnectorApp.Services;

using TheConnectorApp.CopyStations;

namespace TheConnectorApp;

public partial class Form1
{
    private void InitializeRdpResolutionOptions()
    {
        _suppressRdpResolutionEvent = true;
        rdpResolutionComboBox.Items.Clear();
        foreach (var option in _rdpResOptions)
        {
            rdpResolutionComboBox.Items.Add(option.Label);
        }
        SetRdpResolutionSelection(_rdpResolutionKey);
        _suppressRdpResolutionEvent = false;
    }

    private void SetRdpResolutionSelection(string key)
    {
        var option = _rdpResOptions.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(option.Key)) option = _rdpResOptions[0];
        _rdpResolutionKey = option.Key;
        var index = Array.FindIndex(_rdpResOptions, o => o.Key == option.Key);
        if (index >= 0 && index < rdpResolutionComboBox.Items.Count)
        {
            _suppressRdpResolutionEvent = true;
            rdpResolutionComboBox.SelectedIndex = index;
            _suppressRdpResolutionEvent = false;
        }
    }

    private (int? Width, int? Height) GetSelectedRdpResolution()
    {
        var option = _rdpResOptions.FirstOrDefault(o => string.Equals(o.Key, _rdpResolutionKey, StringComparison.OrdinalIgnoreCase));
        return (option.Width, option.Height);
    }

    private void VncButton_Click(object? sender, EventArgs e)
    {
        // 2026-09-10 (v7.11.8): a Copy tab's VNC works like Router: it opens VNC
        // straight to the station, so it needs no SSH session.
        if (ActiveTabIsCopy)
        {
            StartDirectVncFlow();
            return;
        }

        if (!RequireConnection("opening VNC")) return;
        ActiveContext.LaunchVnc(_vncPassword);
    }

    private void SfcsButton_Click(object? sender, EventArgs e)
    {
        if (!RequireConnection("opening SFCS")) return;
        ActiveContext.LaunchSfcs();
    }

    private async void ShellButton_Click(object? sender, EventArgs e)
    {
        if (!RequireConnection("opening Shell")) return;
        var context = ActiveContext;
        try { await OpenNativeShellAsync(context); }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            _messagingModule.ShowError("Shell Error", "The Shell companion could not be opened. Verify the installed terminal runtime.");
        }
    }

    private async void CcsShellButton_Click(object? sender, EventArgs e)
    {
        var context = ActiveContext;
        ccsShellButton.Enabled = false;
        try
        {
            if (!RequireConnection("opening CCS-Shell")) return;
            var ccsUser = ccsUsernameBox.Text.Trim();
            var ccsPass = ccsPasswordBox.Text;
            if (string.IsNullOrWhiteSpace(ccsUser) || string.IsNullOrWhiteSpace(ccsPass))
            {
                _messagingModule.ShowInfo("CCS Credentials Required", "Enter CCS credentials before opening CCS-Shell.");
                return;
            }
            PersistCcsCredentials();
            await context.LaunchCcsShell(ccsUser, ccsPass);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            NetLog.Error(NetLogCategory.Ssh, context.TabSlug, "ui.launch.ccs_shell.fail",
                "CCS-Shell failed", ex);
            _messagingModule.ShowError("CCS-Shell Error", ex.Message);
        }
        finally
        {
            UpdateSessionButtons();
        }
    }

    private void LogsButton_Click(object? sender, EventArgs e)
    {
        if (!RequireTailSelected(out _, includeCurrent: true)) return;
        ActiveContext.LaunchLogs();
    }

    private void RouterButton_Click(object? sender, EventArgs e)
    {
        if (!RequireTailSelected(out _, includeCurrent: true)) return;
        // Guard the IP that LaunchRouter will use (override-aware).
        var targetIp = ActiveContext.TargetIp;
        if (string.IsNullOrWhiteSpace(targetIp))
        {
            _messagingModule.ShowError("Missing IP", "No IP for that tail.");
            return;
        }
        ActiveContext.LaunchRouter();
    }

    // 2026-09-10 (v7.11.8): a Copy tab's VNC button opens VNC straight to the
    // station, with or without an SSH session, and signs in with the Copy
    // Station login.
    private void StartDirectVncFlow()
    {
        var targetIp = ActiveContext.TargetIp;
        if (string.IsNullOrWhiteSpace(targetIp))
        {
            _messagingModule.ShowError("Missing IP", "No IP for that tail.");
            return;
        }

        var copyVnc = CopyStationLaunchPolicy.VncCredentials(CurrentCopyStationCredentials());
        ActiveContext.LaunchDirectVnc(copyVnc?.Password, copyVnc?.User, "Copy-Stations");
    }

    private void StartRdpFlow()
    {
        // RDP launch — read validated IP from the active context so an
        // override applies just like for SSH/FTP/Router/Shell.
        var targetIp = ActiveContext.TargetIp;
        if (string.IsNullOrWhiteSpace(targetIp))
        {
            _messagingModule.ShowError("Missing IP", "No IP for that tail.");
            return;
        }
        var workingArea = Screen.PrimaryScreen?.WorkingArea ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1600, 900);
        var (selectedWidth, selectedHeight) = GetSelectedRdpResolution();
        int desiredWidth = selectedWidth ?? workingArea.Width;
        int desiredHeight = selectedHeight ?? workingArea.Height;

        // 2026-09-09 (v7.10.0): a Copy tab signs in with the Organization login, maps
        // no drives, and prompts unless BOTH halves are set. persistCredentials
        // is ALWAYS false so the aircraft RDP credential is never overwritten
        // (spec section 7.2).
        if (ActiveTabIsCopy)
        {
            var plan = CopyStationLaunchPolicy.PlanRdp(CurrentCopyStationCredentials());
            ActiveContext.LaunchRdp(
                plan.Username, plan.Password, desiredWidth, desiredHeight,
                _rdpSmartSizing, _rdpClipboardEnabled, _rdpAutoReconnect,
                plan.MapAllDrives, plan.ExtraFolders,
                promptForCredentials: plan.PromptForCredentials,
                persistCredentials: plan.PersistAircraftRdpCredentials);
            UpdateSelectionLock();
            return;
        }

        var user = rdpUsernameBox.Text.Trim();
        var pass = rdpPasswordBox.Text;
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
        {
            _messagingModule.ShowInfo("RDP Credentials Required", "Enter RDP credentials on the Credentials page first.");
            return;
        }

        ActiveContext.LaunchRdp(user, pass, desiredWidth, desiredHeight,
            _rdpSmartSizing, _rdpClipboardEnabled, _rdpAutoReconnect,
            _mapAllDrives, _rdpExtraFolders);
        UpdateSelectionLock();
    }
}
