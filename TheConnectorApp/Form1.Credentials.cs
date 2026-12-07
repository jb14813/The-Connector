using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    private void PersistMainCredentials()
    {
        var u = usernameBox.Text.Trim();
        var p = passwordBox.Text;
        if (string.IsNullOrWhiteSpace(u) || string.IsNullOrWhiteSpace(p))
        {
            // Both fields must be non-empty to save; if either is cleared,
            // delete the stored credential so old secrets don't persist.
            try { CredentialStore.DeleteCredential(CredentialStore.TargetMain); }
            catch { /* best-effort — credential may not exist */ }
            return;
        }

        try
        {
            CredentialStore.SaveMain(u, p);
            // Update saved credentials for auto-recovery on ALL tabs so password
            // changes take effect without requiring a manual reconnect.
            // Previously only updated ActiveContext — other tabs' auto-recovery
            // would fail with stale credentials.
            foreach (var ctx in _contexts)
                ctx.UpdateSshCredentials(u, p);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to save main credentials", ex);
        }
    }

    private void PersistCcsCredentials()
    {
        var u = ccsUsernameBox.Text.Trim();
        var p = ccsPasswordBox.Text;
        if (string.IsNullOrWhiteSpace(u) || string.IsNullOrWhiteSpace(p))
        {
            try { CredentialStore.DeleteCredential(CredentialStore.TargetCcs); }
            catch { /* best-effort */ }
            return;
        }

        try
        {
            CredentialStore.SaveCcs(u, p);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to save CCS credentials", ex);
        }
    }

    private void PersistRdpCredentials()
    {
        var u = rdpUsernameBox.Text.Trim();
        var p = rdpPasswordBox.Text;
        if (string.IsNullOrWhiteSpace(u) || string.IsNullOrWhiteSpace(p))
        {
            try { CredentialStore.DeleteCredential(CredentialStore.TargetRdp); }
            catch { /* best-effort */ }
            return;
        }

        try
        {
            CredentialStore.SaveRdp(u, p);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to save RDP credentials", ex);
        }
    }

    private void PersistVncPassword()
    {
        var p = _vncPasswordBox?.Text;
        if (string.IsNullOrWhiteSpace(p))
        {
            _vncPassword = null;
            try { CredentialStore.DeleteCredential(CredentialStore.TargetVnc); }
            catch { /* best-effort */ }
            return;
        }
        _vncPassword = p;
        try { CredentialStore.SaveVnc(p); }
        catch (Exception ex) { AssistantLogger.Error("Failed to save VNC password", ex); }
    }

    private void CredentialSaveButton_Click(object? sender, EventArgs e)
    {
        PersistMainCredentials();
        PersistCcsCredentials();
        PersistRdpCredentials();
        PersistVncPassword();
        ShowMode(UiMode.Main);
    }

    private void UsernameBox_Leave(object? sender, EventArgs e)
    {
        PersistMainCredentials();
    }

    private void PasswordBox_Leave(object? sender, EventArgs e)
    {
        PersistMainCredentials();
    }

    private void CcsUsernameBox_Leave(object? sender, EventArgs e)
    {
        PersistCcsCredentials();
    }

    private void RdpUsernameBox_Leave(object? sender, EventArgs e)
    {
        PersistRdpCredentials();
    }

    private void RdpPasswordBox_Leave(object? sender, EventArgs e)
    {
        PersistRdpCredentials();
    }

    private void CcsPasswordBox_Leave(object? sender, EventArgs e)
    {
        PersistCcsCredentials();
    }

    private void BuildQbApPanel()
    {
        int margin = LayoutMarginPx;
        int gap = ScaleLogical(8);
        int sectionGap = ScaleLogical(12);
        int left = margin;
        int fieldWidth = _contentRight - left;

        _qbApPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Visible = false
        };

        int currentY = margin;

        var qbUserLabel = new Label { Text = "Quickbase User", Location = new Point(left, currentY), AutoSize = true };
        currentY = qbUserLabel.Bottom + gap;
        _qbUsernameBox = new TextBox { Location = new Point(left, currentY), Width = fieldWidth, TabIndex = 0 };
        currentY = _qbUsernameBox.Bottom + sectionGap;

        var qbPassLabel = new Label { Text = "Quickbase Password", Location = new Point(left, currentY), AutoSize = true };
        currentY = qbPassLabel.Bottom + gap;
        _qbPasswordBox = new TextBox { Location = new Point(left, currentY), Width = fieldWidth, UseSystemPasswordChar = true, TabIndex = 1 };
        currentY = _qbPasswordBox.Bottom + sectionGap;

        var apUserLabel = new Label { Text = "AssetPanda User", Location = new Point(left, currentY), AutoSize = true };
        currentY = apUserLabel.Bottom + gap;
        _apUsernameBox = new TextBox { Location = new Point(left, currentY), Width = fieldWidth, TabIndex = 2 };
        currentY = _apUsernameBox.Bottom + sectionGap;

        var apPassLabel = new Label { Text = "AssetPanda Password", Location = new Point(left, currentY), AutoSize = true };
        currentY = apPassLabel.Bottom + gap;
        _apPasswordBox = new TextBox { Location = new Point(left, currentY), Width = fieldWidth, UseSystemPasswordChar = true, TabIndex = 3 };

        _qbApSaveButton = new Button
        {
            Text = "Save",
            Size = ScaleSize(new Size(100, 30)),
            TabIndex = 4
        };
        _qbApSaveButton.Click += (_, _) => SaveAssistantSettings();

        _qbApPanel.Controls.Add(qbUserLabel);
        _qbApPanel.Controls.Add(_qbUsernameBox);
        _qbApPanel.Controls.Add(qbPassLabel);
        _qbApPanel.Controls.Add(_qbPasswordBox);
        _qbApPanel.Controls.Add(apUserLabel);
        _qbApPanel.Controls.Add(_apUsernameBox);
        _qbApPanel.Controls.Add(apPassLabel);
        _qbApPanel.Controls.Add(_apPasswordBox);
        _qbApPanel.Controls.Add(_qbApSaveButton);

        _qbApPanel.Resize += (_, _) => LayoutQbApPanel();

        Controls.Add(_qbApPanel);
    }

    private void LoadAssistantUi()
    {
        var qbCred = CredentialStore.LoadQuickbase();
        var apCred = CredentialStore.LoadAssetPanda();

        var qbUser = qbCred?.Username ?? string.Empty;
        var qbPass = qbCred?.Password ?? string.Empty;
        var apUser = apCred?.Username ?? string.Empty;
        var apPass = apCred?.Password ?? string.Empty;

        if (_qbUsernameBox is not null) _qbUsernameBox.Text = qbUser;
        if (_qbPasswordBox is not null) _qbPasswordBox.Text = qbPass;
        if (_apUsernameBox is not null) _apUsernameBox.Text = apUser;
        if (_apPasswordBox is not null) _apPasswordBox.Text = apPass;

        _quickLinksModule?.SetCredentials(qbUser, qbPass, apUser, apPass);
    }

    private void SaveAssistantSettings()
    {
        var qbUser = _qbUsernameBox?.Text?.Trim() ?? string.Empty;
        var apUser = _apUsernameBox?.Text?.Trim() ?? string.Empty;
        var qbPass = _qbPasswordBox?.Text ?? string.Empty;
        var apPass = _apPasswordBox?.Text ?? string.Empty;

        if (ShouldSaveAssistantCredential(qbUser, qbPass))
        {
            try { CredentialStore.SaveQuickbase(qbUser, qbPass); }
            catch (Exception ex) { AssistantLogger.Error("Failed to save Quickbase credentials", ex); }
        }
        else if (ShouldDeleteAssistantCredential(qbUser, qbPass))
        {
            try { CredentialStore.DeleteCredential(CredentialStore.TargetQuickbase); }
            catch { /* best-effort */ }
        }
        if (ShouldSaveAssistantCredential(apUser, apPass))
        {
            try { CredentialStore.SaveAssetPanda(apUser, apPass); }
            catch (Exception ex) { AssistantLogger.Error("Failed to save AssetPanda credentials", ex); }
        }
        else if (ShouldDeleteAssistantCredential(apUser, apPass))
        {
            try { CredentialStore.DeleteCredential(CredentialStore.TargetAssetPanda); }
            catch { /* best-effort */ }
        }

        SaveSettings();
        // Use resolved credentials (falls back to stored values) so the module
        // does not receive empty strings when the user only cleared a textbox
        var resolved = ResolveAssistantCredsFromUi();
        _quickLinksModule!.SetCredentials(resolved.QbUser, resolved.QbPass, resolved.ApUser, resolved.ApPass);
        ShowMode(UiMode.Main);
        _ = _quickLinksModule.ReinitializeSessionsAsync()
            .ContinueWith(t => AssistantLogger.Error("ReinitializeSessionsAsync failed", t.Exception?.InnerException), TaskContinuationOptions.OnlyOnFaulted);
    }

    private (string QbUser, string QbPass, string ApUser, string ApPass) ResolveAssistantCredsFromUi()
    {
        var qbStored = CredentialStore.LoadQuickbase();
        var apStored = CredentialStore.LoadAssetPanda();
        var qbUser = _qbUsernameBox?.Text?.Trim();
        var apUser = _apUsernameBox?.Text?.Trim();
        var qbPass = _qbPasswordBox?.Text;
        var apPass = _apPasswordBox?.Text;

        var qb = ResolveAssistantCredentialPair(qbUser, qbPass, qbStored);
        var ap = ResolveAssistantCredentialPair(apUser, apPass, apStored);

        return (qb.User, qb.Password, ap.User, ap.Password);
    }

    internal static bool ShouldDeleteAssistantCredential(string? userText, string? passwordText) =>
        string.IsNullOrWhiteSpace(userText) && string.IsNullOrWhiteSpace(passwordText);

    private static bool ShouldSaveAssistantCredential(string? userText, string? passwordText) =>
        !string.IsNullOrWhiteSpace(userText) && !string.IsNullOrWhiteSpace(passwordText);

    internal static (string User, string Password) ResolveAssistantCredentialPair(
        string? userText,
        string? passwordText,
        (string Username, string Password)? stored)
    {
        var hasUser = !string.IsNullOrWhiteSpace(userText);
        var hasPassword = !string.IsNullOrWhiteSpace(passwordText);

        if (hasUser && hasPassword)
            return (userText!.Trim(), passwordText!);

        if (stored.HasValue)
            return (stored.Value.Username, stored.Value.Password);

        return (
            hasUser ? userText!.Trim() : string.Empty,
            hasPassword ? passwordText! : string.Empty);
    }
}
