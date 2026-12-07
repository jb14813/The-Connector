using TheConnectorApp.CopyStations;
using TheConnectorApp.Services;

namespace TheConnectorApp;

// 2026-09-09 (v7.10.0): the Copy-Stations settings page. Mirrors BuildQbApPanel
// exactly (dynamic Panel, no Designer entry) so the shipped Designer file is
// never touched. Two logins plus Save and Back: the Copy Station login serves
// SSH and VNC, the Organization login serves RDP.
public partial class Form1
{
    private void BuildCopyStationsPanel()
    {
        int margin = LayoutMarginPx;
        int gap = ScaleLogical(8);
        int sectionGap = ScaleLogical(12);
        int left = margin;
        int fieldWidth = _contentRight - left;

        _copyStationsPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Visible = false
        };

        int currentY = margin;
        int tabIndex = 0;

        // Local helper: one label above one box, advancing currentY.
        TextBox AddField(string caption, bool isPassword)
        {
            var label = new Label { Text = caption, Location = new Point(left, currentY), AutoSize = true };
            currentY = label.Bottom + gap;
            var box = new TextBox
            {
                Location = new Point(left, currentY),
                Width = fieldWidth,
                UseSystemPasswordChar = isPassword,
                TabIndex = tabIndex++
            };
            // Persist on leave, matching the Credentials page's behavior. A
            // refused Organization username is simply not stored here; Save and
            // Back are where the user is told why.
            box.Leave += (_, _) => PersistCopyStationCredentials();
            currentY = box.Bottom + sectionGap;
            _copyStationsPanel.Controls.Add(label);
            _copyStationsPanel.Controls.Add(box);
            return box;
        }

        _copyStationUserBox = AddField("Copy Station Username", isPassword: false);
        _copyStationPassBox = AddField("Copy Station Password", isPassword: true);
        _copyRdpUserBox = AddField("Organization Username", isPassword: false);
        // Organization sign-ins are always name@example.com; the grey hint shows
        // the domain while the box is empty.
        _copyRdpUserBox.PlaceholderText = OrganizationLogin.Domain;
        _copyRdpPassBox = AddField("Organization Password", isPassword: true);

        _copyStationsSaveButton = new Button
        {
            Text = "Save",
            Size = ScaleSize(new Size(100, 30)),
            TabIndex = tabIndex++
        };
        _copyStationsSaveButton.Click += (_, _) => TryLeaveCopyStationsPage();

        _copyStationsBackButton = new Button
        {
            Text = "Back",
            Size = ScaleSize(new Size(100, 30)),
            TabIndex = tabIndex
        };
        // Back also persists: leaving the page must not silently drop an edit
        // the user made without tabbing out of the last box.
        _copyStationsBackButton.Click += (_, _) => TryLeaveCopyStationsPage();

        _copyStationsPanel.Controls.Add(_copyStationsSaveButton);
        _copyStationsPanel.Controls.Add(_copyStationsBackButton);
        _copyStationsPanel.Resize += (_, _) => LayoutCopyStationsPanel();

        Controls.Add(_copyStationsPanel);
    }

    private void LayoutCopyStationsPanel()
    {
        if (_copyStationsPanel is null || _copyStationsSaveButton is null || _copyStationsBackButton is null) return;
        int margin = LayoutMarginPx;
        int left = margin;
        int boxWidth = _contentRight - left;
        int gap = ScaleLogical(8);

        foreach (var box in CopyStationBoxes())
        {
            if (box is not null) box.Width = boxWidth;
        }

        int contentBottom = _copyRdpPassBox?.Bottom ?? margin;
        int rowTop = Math.Max(contentBottom + margin,
            _copyStationsPanel.ClientSize.Height - margin - _copyStationsSaveButton.Height);
        _copyStationsSaveButton.Top = rowTop;
        _copyStationsSaveButton.Left = _contentRight - _copyStationsSaveButton.Width;
        _copyStationsBackButton.Top = rowTop;
        _copyStationsBackButton.Left = _copyStationsSaveButton.Left - gap - _copyStationsBackButton.Width;
    }

    private Size GetCopyStationsPreferredSize()
    {
        if (_copyStationsPanel is null) return _settingsClientSize;
        int margin = LayoutMarginPx;
        int buttonRowSpace = (_copyStationsSaveButton?.Height ?? ScaleLogical(30)) + margin;
        var contentControls = _copyStationsPanel.Controls.Cast<Control>()
            .Where(c => c != _copyStationsSaveButton && c != _copyStationsBackButton)
            .DefaultIfEmpty();
        int maxRight = contentControls.Max(c => c?.Right ?? 0);
        int maxBottom = contentControls.Max(c => c?.Bottom ?? 0);
        int width = maxRight + margin;
        int height = maxBottom + margin + buttonRowSpace + TabBarH;
        return new Size(width, height);
    }

    private void LoadCopyStationsUi()
    {
        var station = CredentialStore.LoadCopyStation();
        var copyRdpCredentials = CredentialStore.LoadCopyRdp();

        if (_copyStationUserBox is not null) _copyStationUserBox.Text = station?.Username ?? string.Empty;
        if (_copyStationPassBox is not null) _copyStationPassBox.Text = station?.Password ?? string.Empty;
        if (_copyRdpUserBox is not null) _copyRdpUserBox.Text = copyRdpCredentials?.Username ?? string.Empty;
        if (_copyRdpPassBox is not null) _copyRdpPassBox.Text = copyRdpCredentials?.Password ?? string.Empty;
    }

    // Save and Back both persist, and both stay on the page while the Organization
    // username lacks @example.com, so a refused name is never silently dropped.
    private void TryLeaveCopyStationsPage()
    {
        if (!PersistCopyStationCredentials())
        {
            _messagingModule.ShowInfo(
                "Organization Username",
                $"Enter your Organization username as name{OrganizationLogin.Domain}, or leave it blank.");
            _copyRdpUserBox?.Focus();
            return;
        }

        ShowMode(UiMode.Main);
    }

    // False when the Organization username was refused. The Copy Station login is
    // still saved, and the stored Organization login is left exactly as it was.
    private bool PersistCopyStationCredentials()
    {
        SaveOrDeleteCopyCredential(
            _copyStationUserBox?.Text, _copyStationPassBox?.Text,
            CredentialStore.SaveCopyStation, CredentialStore.DeleteCopyStation, "Copy Station");

        var copyRdpUser = _copyRdpUserBox?.Text;
        // Blank is allowed (no Organization login); anything else needs the domain.
        if (!string.IsNullOrWhiteSpace(copyRdpUser) && !OrganizationLogin.IsValidUsername(copyRdpUser))
        {
            return false;
        }

        SaveOrDeleteCopyCredential(
            copyRdpUser, _copyRdpPassBox?.Text,
            CredentialStore.SaveCopyRdp, () => CredentialStore.DeleteCredential(CredentialStore.TargetCopyRdp), "Organization");
        return true;
    }

    // Both halves blank deletes the entry; anything else is stored as typed.
    // Unlike the QB+AP page this saves half-filled pairs on purpose: an RDP
    // username with no password is a valid prefill-only configuration, and the
    // launch policy decides what a half pair means (spec section 8).
    private static void SaveOrDeleteCopyCredential(
        string? userText,
        string? passwordText,
        Action<string, string> save,
        Action delete,
        string label)
    {
        var user = userText?.Trim() ?? string.Empty;
        var password = passwordText ?? string.Empty;

        if (string.IsNullOrWhiteSpace(user) && string.IsNullOrWhiteSpace(password))
        {
            try { delete(); }
            catch { /* best-effort: nothing stored is the desired end state */ }
            return;
        }

        try { save(user, password); }
        catch (Exception ex) { AssistantLogger.Error($"Failed to save {label} credentials", ex); }
    }

    // Snapshot read by StartRdpFlow / StartSshFlow / VncButton_Click. Reads the
    // live boxes so an edit applies before the user leaves the page.
    private CopyStationCredentials CurrentCopyStationCredentials() =>
        new(
            _copyStationUserBox?.Text,
            _copyStationPassBox?.Text,
            _copyRdpUserBox?.Text,
            _copyRdpPassBox?.Text);

    private IEnumerable<TextBox?> CopyStationBoxes()
    {
        yield return _copyStationUserBox;
        yield return _copyStationPassBox;
        yield return _copyRdpUserBox;
        yield return _copyRdpPassBox;
    }
}
