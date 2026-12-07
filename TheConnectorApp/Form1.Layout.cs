using System.Drawing.Drawing2D;

namespace TheConnectorApp;

public partial class Form1
{
    private void SetClientArea(Size size)
    {
        if (!_clientAreaResizeEnabled)
        {
            return;
        }

        var working = Screen.FromControl(this).WorkingArea;

        var targetSize = GetClampedClientArea(size, working);
        int targetWidth = targetSize.Width;
        int targetHeight = targetSize.Height;
        bool needsScroll = targetSize != size;

        if (needsScroll)
        {
            AutoScroll = true;
            AutoScrollMinSize = size;
        }
        else
        {
            AutoScrollMinSize = Size.Empty;
            AutoScrollPosition = Point.Empty;
            AutoScroll = false;
        }

        Point desired = Location;
        int maxX = Math.Max(working.Left, working.Right - targetWidth);
        int maxY = Math.Max(working.Top, working.Bottom - targetHeight);
        int newX = Math.Min(Math.Max(desired.X, working.Left), maxX);
        int newY = Math.Min(Math.Max(desired.Y, working.Top), maxY);

        ClientSize = new Size(targetWidth, targetHeight);
        Location = new Point(newX, newY);

        if (settingsPanel.Visible) LayoutSettingsPanel();
        if (rdpPanel.Visible) LayoutRdpPanel();
        if (ftpPanel.Visible) LayoutFtpPanel();
    }

    private Size GetClampedClientArea(Size size)
    {
        var working = Screen.FromControl(this).WorkingArea;
        return GetClampedClientArea(size, working);
    }

    private static Size GetClampedClientArea(Size size, Rectangle working)
    {
        int targetWidth = size.Width;
        int targetHeight = size.Height;

        if (size.Width > working.Width - 10)
        {
            targetWidth = Math.Max(320, working.Width - 10);
        }

        if (size.Height > working.Height - 10)
        {
            targetHeight = Math.Max(220, working.Height - 10);
        }

        return new Size(targetWidth, targetHeight);
    }

    private void LayoutCredentialsPanel()
    {
        int gap = ScaleLogical(8);
        int sectionGap = ScaleLogical(12);
        int margin = LayoutMarginPx;
        int left = margin;

        int currentY = margin;

        usernameLabel.Left = left;
        usernameLabel.Top = currentY;
        currentY = usernameLabel.Bottom + gap;
        usernameBox.Left = left;
        usernameBox.Top = currentY;
        usernameBox.Width = _contentRight - left;

        currentY = usernameBox.Bottom + sectionGap;
        passwordLabel.Left = left;
        passwordLabel.Top = currentY;
        currentY = passwordLabel.Bottom + gap;
        passwordBox.Left = left;
        passwordBox.Top = currentY;
        passwordBox.Width = _contentRight - left;

        currentY = passwordBox.Bottom + sectionGap;
        ccsUsernameLabel.Left = left;
        ccsUsernameLabel.Top = currentY;
        currentY = ccsUsernameLabel.Bottom + gap;
        ccsUsernameBox.Left = left;
        ccsUsernameBox.Top = currentY;
        ccsUsernameBox.Width = _contentRight - left;

        currentY = ccsUsernameBox.Bottom + sectionGap;
        ccsPasswordLabel.Left = left;
        ccsPasswordLabel.Top = currentY;
        currentY = ccsPasswordLabel.Bottom + gap;
        ccsPasswordBox.Left = left;
        ccsPasswordBox.Top = currentY;
        ccsPasswordBox.Width = _contentRight - left;

        currentY = ccsPasswordBox.Bottom + sectionGap;
        rdpUsernameLabel.Left = left;
        rdpUsernameLabel.Top = currentY;
        currentY = rdpUsernameLabel.Bottom + gap;
        rdpUsernameBox.Left = left;
        rdpUsernameBox.Top = currentY;
        rdpUsernameBox.Width = _contentRight - left;

        currentY = rdpUsernameBox.Bottom + sectionGap;
        rdpPasswordLabel.Left = left;
        rdpPasswordLabel.Top = currentY;
        currentY = rdpPasswordLabel.Bottom + gap;
        rdpPasswordBox.Left = left;
        rdpPasswordBox.Top = currentY;
        rdpPasswordBox.Width = _contentRight - left;

        if (_vncPasswordLabel != null && _vncPasswordBox != null)
        {
            currentY = rdpPasswordBox.Bottom + sectionGap;
            _vncPasswordLabel.Left = left;
            _vncPasswordLabel.Top = currentY;
            currentY = _vncPasswordLabel.Bottom + gap;
            _vncPasswordBox.Left = left;
            _vncPasswordBox.Top = currentY;
            _vncPasswordBox.Width = _contentRight - left;
        }

        currentY = (_vncPasswordBox?.Bottom ?? rdpPasswordBox.Bottom) + sectionGap;
        int saveTop = Math.Max(currentY, credentialPanel.ClientSize.Height - margin - credentialSaveButton.Height);
        credentialSaveButton.Top = saveTop;
        credentialSaveButton.Left = _contentRight - credentialSaveButton.Width;
    }

    private Size GetCredentialPreferredSize()
    {
        int margin = LayoutMarginPx;
        int saveButtonSpace = credentialSaveButton.Height + margin;
        var contentControls = credentialPanel.Controls.Cast<Control>()
            .Where(c => c != credentialSaveButton)
            .DefaultIfEmpty();
        int maxRight = contentControls.Max(c => c?.Right ?? 0);
        int maxBottom = contentControls.Max(c => c?.Bottom ?? 0);
        int width = maxRight + margin;
        int height = maxBottom + margin + saveButtonSpace + TabBarH;
        return new Size(width, height);
    }

    private void LayoutSettingsPanel()
    {
        int gap = ScaleLogical(8);
        int sectionGap = ScaleLogical(12);
        int margin = LayoutMarginPx;
        int left = margin;

        settingsHeaderLabel.Left = left;
        int currentY = (settingsHeaderLabel.Visible ? settingsHeaderLabel.Bottom : margin) + sectionGap;
        trayToggleCheckBox.Left = left;
        trayToggleCheckBox.Top = currentY;

        // Update-check toggles stack under the tray toggle (8 px between
        // related checkboxes, then the usual 12 px section gap — all
        // ScaleLogical'd, per the Form1 DPI rule).
        currentY = trayToggleCheckBox.Bottom + gap;
        startupUpdateCheckBox.Left = left;
        startupUpdateCheckBox.Top = currentY;

        currentY = startupUpdateCheckBox.Bottom + gap;
        dailyUpdateCheckBox.Left = left;
        dailyUpdateCheckBox.Top = currentY;

        currentY = dailyUpdateCheckBox.Bottom + sectionGap;
        csvPathLabel.Left = left;
        csvPathLabel.Top = currentY;

        currentY = csvPathLabel.Bottom + gap;
        csvPathBox.Left = left;
        csvPathBox.Top = currentY;
        csvBrowseButton.Left = _contentRight - csvBrowseButton.Width;
        csvBrowseButton.Top = currentY;
        csvPathBox.Width = csvBrowseButton.Left - gap - csvPathBox.Left;

        // 2026-05-11 (v7.0.16): chime rows. Two rows × (Label, read-only
        // TextBox, Change, Test, Clear). Buttons right-anchored from the
        // panel's right edge so they line up across both rows; the path
        // TextBox fills the space between the label column and the
        // leftmost button.
        // 2026-05-12 (v7.0.22): chime rows moved up above the shortcut
        // buttons; shortcut buttons now share the bottom row with Back.
        int chimeButtonWidth = ScaleLogical(80);
        int chimeSmallButtonWidth = ScaleLogical(60);
        int clearRight = _contentRight;
        int testRight = clearRight - chimeSmallButtonWidth - gap;
        int changeRight = testRight - chimeSmallButtonWidth - gap;
        int pathLeft = left;

        currentY = csvPathBox.Bottom + sectionGap;
        readyChimeLabel.Left = left;
        readyChimeLabel.Top = currentY;

        currentY = readyChimeLabel.Bottom + gap;
        readyChimeClearButton.Left = clearRight - chimeSmallButtonWidth;
        readyChimeClearButton.Top = currentY;
        readyChimeClearButton.Width = chimeSmallButtonWidth;
        readyChimeTestButton.Left = testRight - chimeSmallButtonWidth;
        readyChimeTestButton.Top = currentY;
        readyChimeTestButton.Width = chimeSmallButtonWidth;
        readyChimeChangeButton.Left = changeRight - chimeButtonWidth;
        readyChimeChangeButton.Top = currentY;
        readyChimeChangeButton.Width = chimeButtonWidth;
        readyChimePathBox.Left = pathLeft;
        readyChimePathBox.Top = currentY;
        readyChimePathBox.Width = readyChimeChangeButton.Left - gap - pathLeft;

        currentY = readyChimePathBox.Bottom + sectionGap;
        troubleChimeLabel.Left = left;
        troubleChimeLabel.Top = currentY;

        currentY = troubleChimeLabel.Bottom + gap;
        troubleChimeClearButton.Left = clearRight - chimeSmallButtonWidth;
        troubleChimeClearButton.Top = currentY;
        troubleChimeClearButton.Width = chimeSmallButtonWidth;
        troubleChimeTestButton.Left = testRight - chimeSmallButtonWidth;
        troubleChimeTestButton.Top = currentY;
        troubleChimeTestButton.Width = chimeSmallButtonWidth;
        troubleChimeChangeButton.Left = changeRight - chimeButtonWidth;
        troubleChimeChangeButton.Top = currentY;
        troubleChimeChangeButton.Width = chimeButtonWidth;
        troubleChimePathBox.Left = pathLeft;
        troubleChimePathBox.Top = currentY;
        troubleChimePathBox.Width = troubleChimeChangeButton.Left - gap - pathLeft;

        // 2026-05-12 (v7.0.22): bottom row — three buttons inline:
        //   [Desktop Shortcut] [Start Menu Shortcut]        [Back]
        // settingsBackButton stays right-anchored at _contentRight;
        // the two shortcut buttons split the space between the left
        // margin and the back button equally. Designer Width on the
        // shortcuts is 200px which doesn't fit alongside Back at the
        // current panel width, so we recompute their widths here.
        // 2026-05-20 (v7.1.5): Bottom group is now two stacked action rows
        // forming a 2x2 grid (top-right slot reserved for a future button):
        //   [Check for Updates]
        //   [Desktop Shortcut] [Start Menu Shortcut]              [Back]
        // Check-for-Updates matches createDesktopShortcutButton's width and
        // left edge. Tight rowGap between the two stacked rows so they read
        // as one unit; the chime → grid gap stays sectionGap so the grid
        // visually attaches to the bottom rather than to the chime block.
        currentY = troubleChimePathBox.Bottom + sectionGap;
        int rowH = settingsBackButton.Height;
        int rowGap = gap;

        // bottomTop is the Y of the action row. Anchored to the panel
        // bottom when there is room; otherwise flows just below the chime
        // block leaving space for the Check-for-Updates row above.
        int bottomTop = Math.Max(
            currentY + rowH + rowGap,
            settingsPanel.ClientSize.Height - margin - rowH);

        settingsBackButton.Top = bottomTop;
        settingsBackButton.Left = _contentRight - settingsBackButton.Width;

        int shortcutAvail = settingsBackButton.Left - left - (gap * 2);
        int shortcutBtnWidth = shortcutAvail / 2;
        createDesktopShortcutButton.Top = bottomTop;
        createDesktopShortcutButton.Left = left;
        createDesktopShortcutButton.Width = shortcutBtnWidth;
        createStartMenuShortcutButton.Top = bottomTop;
        createStartMenuShortcutButton.Left = createDesktopShortcutButton.Right + gap;
        createStartMenuShortcutButton.Width = shortcutBtnWidth;

        // Check-for-Updates: directly above createDesktopShortcutButton,
        // same left edge and width.
        checkForUpdatesButton.Top = bottomTop - rowGap - rowH;
        checkForUpdatesButton.Left = left;
        checkForUpdatesButton.Width = shortcutBtnWidth;
    }

    private void LayoutFtpPanel()
    {
        int gap = ScaleLogical(8);
        int sectionGap = ScaleLogical(12);
        int margin = LayoutMarginPx;
        int left = margin;

        ftpHeaderLabel.Left = left;
        int currentY = (ftpHeaderLabel.Visible ? ftpHeaderLabel.Bottom : margin) + sectionGap;
        ftpLocalPathLabel.Left = left;
        ftpLocalPathLabel.Top = currentY;

        currentY = ftpLocalPathLabel.Bottom + gap;
        ftpLocalPathBox.Left = left;
        ftpLocalPathBox.Top = currentY;
        ftpLocalBrowseButton.Left = _contentRight - ftpLocalBrowseButton.Width;
        ftpLocalBrowseButton.Top = currentY;
        ftpLocalPathBox.Width = ftpLocalBrowseButton.Left - gap - ftpLocalPathBox.Left;

        currentY = ftpLocalPathBox.Bottom + gap;
        ftpEnsureTailCheckBox.Left = left;
        ftpEnsureTailCheckBox.Top = currentY;

        currentY = ftpEnsureTailCheckBox.Bottom + gap;
        ftpCreateDailyCheckBox.Left = left;
        ftpCreateDailyCheckBox.Top = currentY;

        currentY = ftpCreateDailyCheckBox.Bottom + sectionGap;
        ccsFtpLocalPathLabel.Left = left;
        ccsFtpLocalPathLabel.Top = currentY;

        currentY = ccsFtpLocalPathLabel.Bottom + gap;
        ccsFtpLocalPathBox.Left = left;
        ccsFtpLocalPathBox.Top = currentY;
        ccsFtpLocalBrowseButton.Left = _contentRight - ccsFtpLocalBrowseButton.Width;
        ccsFtpLocalBrowseButton.Top = currentY;
        ccsFtpLocalPathBox.Width = ccsFtpLocalBrowseButton.Left - gap - ccsFtpLocalPathBox.Left;

        currentY = ccsFtpLocalPathBox.Bottom + sectionGap;
        int backTop = Math.Max(currentY, ftpPanel.ClientSize.Height - margin - ftpBackButton.Height);
        ftpBackButton.Top = backTop;
        ftpBackButton.Left = _contentRight - ftpBackButton.Width;
    }

    private void LayoutRdpPanel()
    {
        int gap = ScaleLogical(8);
        int sectionGap = ScaleLogical(12);
        int margin = LayoutMarginPx;
        int left = margin;

        rdpHeaderLabel.Left = left;
        int currentY = (rdpHeaderLabel.Visible ? rdpHeaderLabel.Bottom : margin) + sectionGap;
        rdpSmartSizingCheckBox.Left = left;
        rdpSmartSizingCheckBox.Top = currentY;

        currentY = rdpSmartSizingCheckBox.Bottom + gap;
        rdpResolutionLabel.Left = left;
        rdpResolutionLabel.Top = currentY;

        currentY = rdpResolutionLabel.Bottom + gap;
        rdpResolutionComboBox.Left = left;
        rdpResolutionComboBox.Top = currentY;
        rdpResolutionComboBox.Width = _contentRight - left;

        currentY = rdpResolutionComboBox.Bottom + gap;
        rdpClipboardCheckBox.Left = left;
        rdpClipboardCheckBox.Top = currentY;

        currentY = rdpClipboardCheckBox.Bottom + gap;
        rdpReconnectCheckBox.Left = left;
        rdpReconnectCheckBox.Top = currentY;

        currentY = rdpReconnectCheckBox.Bottom + sectionGap;
        rdpMapDrivesCheckBox.Left = left;
        rdpMapDrivesCheckBox.Top = currentY;

        currentY = rdpMapDrivesCheckBox.Bottom + sectionGap;
        rdpMapFoldersLabel.Left = left;
        rdpMapFoldersLabel.Top = currentY;

        currentY = rdpMapFoldersLabel.Bottom + gap;
        rdpMapFoldersListBox.Left = left;
        rdpMapFoldersListBox.Top = currentY;
        rdpAddFolderButton.Left = _contentRight - rdpAddFolderButton.Width;
        rdpAddFolderButton.Top = currentY;
        rdpRemoveFolderButton.Left = _contentRight - rdpRemoveFolderButton.Width;
        rdpRemoveFolderButton.Top = rdpAddFolderButton.Bottom + gap;
        rdpMapFoldersListBox.Width = rdpAddFolderButton.Left - gap - rdpMapFoldersListBox.Left;

        currentY = rdpMapFoldersListBox.Bottom + sectionGap;
        int backTop = Math.Max(currentY, rdpPanel.ClientSize.Height - margin - rdpBackButton.Height);
        rdpBackButton.Top = backTop;
        rdpBackButton.Left = _contentRight - rdpBackButton.Width;
    }

    private void LayoutQbApPanel()
    {
        if (_qbApPanel is null || _qbApSaveButton is null) return;
        int margin = LayoutMarginPx;
        int left = margin;
        int boxWidth = _contentRight - left;

        if (_qbUsernameBox is not null) _qbUsernameBox.Width = boxWidth;
        if (_qbPasswordBox is not null) _qbPasswordBox.Width = boxWidth;
        if (_apUsernameBox is not null) _apUsernameBox.Width = boxWidth;
        if (_apPasswordBox is not null) _apPasswordBox.Width = boxWidth;

        int contentBottom = _apPasswordBox?.Bottom ?? margin;
        int saveTop = Math.Max(contentBottom + margin, _qbApPanel.ClientSize.Height - margin - _qbApSaveButton.Height);
        _qbApSaveButton.Top = saveTop;
        _qbApSaveButton.Left = _contentRight - _qbApSaveButton.Width;
    }

    private Size GetSettingsPreferredSize()
    {
        int margin = LayoutMarginPx;
        int backButtonSpace = settingsBackButton.Height + margin;
        // 2026-05-12 (v7.0.23): exclude all three bottom-row buttons (Back +
        // both shortcut buttons), not just Back. v7.0.22 moved the shortcut
        // buttons from the middle to the bottom row inline with Back, but
        // this method still treated them as "content" — their Bottom got
        // counted in maxBottom and then backButtonSpace was added on top,
        // double-counting the bottom-row height and leaving empty space
        // above the bottom row.
        // 2026-05-20 (v7.1.5): also exclude checkForUpdatesButton — it's now
        // bottom-anchored (stacked above the action row), so if we left it
        // in the content list its bottom would feed back into maxBottom and
        // we'd double-count the stacked-rows height. Instead, add an extra
        // rowH + rowGap to the height for the new stacked row.
        var contentControls = settingsPanel.Controls.Cast<Control>()
            .Where(c => c != settingsBackButton
                     && c != createDesktopShortcutButton
                     && c != createStartMenuShortcutButton
                     && c != checkForUpdatesButton)
            .DefaultIfEmpty();
        int maxRight = contentControls.Max(c => c?.Right ?? 0);
        int maxBottom = contentControls.Max(c => c?.Bottom ?? 0);
        int width = maxRight + margin;
        int stackedExtraRow = settingsBackButton.Height + ScaleLogical(8); // rowH + rowGap, matches LayoutSettingsPanel
        int height = maxBottom + margin + stackedExtraRow + backButtonSpace + TabBarH;
        return new Size(width, height);
    }

    private Size GetQbApPreferredSize()
    {
        if (_qbApPanel is null) return _settingsClientSize;
        int margin = LayoutMarginPx;
        int saveButtonSpace = (_qbApSaveButton?.Height ?? ScaleLogical(30)) + margin;
        var contentControls = _qbApPanel.Controls.Cast<Control>()
            .Where(c => c != _qbApSaveButton)
            .DefaultIfEmpty();
        int maxRight = contentControls.Max(c => c?.Right ?? 0);
        int maxBottom = contentControls.Max(c => c?.Bottom ?? 0);
        int width = maxRight + margin;
        int height = maxBottom + margin + saveButtonSpace + TabBarH;
        return new Size(width, height);
    }

    private Size GetFtpPreferredSize()
    {
        int margin = LayoutMarginPx;
        int backButtonSpace = ftpBackButton.Height + margin;
        var contentControls = ftpPanel.Controls.Cast<Control>()
            .Where(c => c != ftpBackButton)
            .DefaultIfEmpty();
        int maxRight = contentControls.Max(c => c?.Right ?? 0);
        int maxBottom = contentControls.Max(c => c?.Bottom ?? 0);
        int width = maxRight + margin;
        int height = maxBottom + margin + backButtonSpace + TabBarH;
        return new Size(width, height);
    }

    private Size GetRdpPreferredSize()
    {
        int margin = LayoutMarginPx;
        int backButtonSpace = rdpBackButton.Height + margin;
        var contentControls = rdpPanel.Controls.Cast<Control>()
            .Where(c => c != rdpBackButton)
            .DefaultIfEmpty();
        int maxRight = contentControls.Max(c => c?.Right ?? 0);
        int maxBottom = contentControls.Max(c => c?.Bottom ?? 0);
        int width = maxRight + margin;
        int height = maxBottom + margin + backButtonSpace + TabBarH;
        return new Size(width, height);
    }

    private void ShowMode(UiMode mode)
    {
        _uiMode = mode;
        bool showMain = mode == UiMode.Main;
        bool showCreds = mode == UiMode.Credentials;
        bool showSettings = mode == UiMode.Settings;
        bool showQbAp = mode == UiMode.QbAp;
        bool showRdp = mode == UiMode.Rdp;
        bool showFtp = mode == UiMode.Ftp;
        bool showCopyStations = mode == UiMode.CopyStations;

        mainPanel.Visible = showMain;
        credentialPanel.Visible = showCreds;
        settingsPanel.Visible = showSettings;
        if (_qbApPanel is not null) _qbApPanel.Visible = showQbAp;
        rdpPanel.Visible = showRdp;
        ftpPanel.Visible = showFtp;
        if (_copyStationsPanel is not null) _copyStationsPanel.Visible = showCopyStations;
        if (_tabStrip != null) _tabStrip.Visible = showMain;
        if (showCreds)
        {
            LayoutCredentialsPanel();
        }
        if (showSettings)
        {
            LayoutSettingsPanel();
        }
        if (showQbAp)
        {
            LoadAssistantUi();
            LayoutQbApPanel();
        }
        if (showRdp)
        {
            LayoutRdpPanel();
        }
        if (showFtp)
        {
            LayoutFtpPanel();
        }
        if (showCopyStations)
        {
            LoadCopyStationsUi();
            LayoutCopyStationsPanel();
        }

        Size targetSize;
        if (showMain)
        {
            targetSize = _currentMainClientSize;
        }
        else if (showCreds)
        {
            targetSize = GetCredentialPreferredSize();
        }
        else if (showSettings)
        {
            targetSize = GetSettingsPreferredSize();
        }
        else if (showQbAp)
        {
            targetSize = GetQbApPreferredSize();
        }
        else if (showFtp)
        {
            targetSize = GetFtpPreferredSize();
        }
        else if (showCopyStations)
        {
            targetSize = GetCopyStationsPreferredSize();
        }
        else
        {
            targetSize = GetRdpPreferredSize();
        }

        SetClientArea(targetSize);

        if (showCreds)
        {
            credentialPanel.BringToFront();
        }
        else if (showSettings)
        {
            LoadSettingsUi();
            settingsPanel.BringToFront();
        }
        else if (showQbAp && _qbApPanel is not null)
        {
            _qbApPanel.BringToFront();
        }
        else if (showRdp)
        {
            LoadSettingsUi();
            rdpPanel.BringToFront();
        }
        else if (showFtp)
        {
            LoadFtpSettingsUi();
            ftpPanel.BringToFront();
        }
        else if (showCopyStations && _copyStationsPanel is not null)
        {
            _copyStationsPanel.BringToFront();
        }
        else
        {
            mainPanel.BringToFront();
            UpdateSessionButtons();
        }

        if (showMain)
        {
            LayoutStatusRow();
        }
    }

    private bool ShouldUseCompactMainLayout()
    {
        if (_uiMode != UiMode.Main)
        {
            return false;
        }

        bool anySecondRowVisible =
            ccsFtpButton.Visible ||
            ccsShellButton.Visible ||
            ccsRebootButton.Visible ||
            sfcsRebootButton.Visible ||
            shutdownButton.Visible ||
            rebootButton.Visible;

        return !anySecondRowVisible;
    }

    private void ApplyMainLayout(bool compact)
    {
        var targetSize = compact ? _mainCompactClientSize : _mainFullClientSize;
        int delta = _mainFullClientSize.Height - targetSize.Height;

        int newCredentialsTop = _credentialsBaseY - delta;
        int newQuickLinksTop = _quickLinksBaseY - delta;
        int rowSpacing = _quickLinksRowSpacing > 0 ? _quickLinksRowSpacing : Math.Max(ScaleLogical(34), assetPandaButton.Height + ScaleLogical(8));
        int newQuickLinksSecondRowTop = (_quickLinksSecondRowBaseY > 0 ? _quickLinksSecondRowBaseY : _quickLinksBaseY + rowSpacing) - delta;

        if (_currentMainClientSize == targetSize &&
            ClientSize == GetClampedClientArea(targetSize) &&
            dplButton.Top == newQuickLinksTop &&
            evmxButton.Top == newQuickLinksTop &&
            mxoButton.Top == newQuickLinksTop &&
            pclButton.Top == newQuickLinksTop &&
            assetPandaButton.Top == newQuickLinksSecondRowTop &&
            flightAwareButton.Top == newQuickLinksSecondRowTop &&
            logsButton.Top == newQuickLinksSecondRowTop &&
            credentialsButton.Top == newCredentialsTop)
        {
            LayoutStatusDots();
            LayoutStatusRow();
            return;
        }

        credentialsButton.Top = newCredentialsTop;
        dplButton.Top = newQuickLinksTop;
        evmxButton.Top = newQuickLinksTop;
        mxoButton.Top = newQuickLinksTop;
        pclButton.Top = newQuickLinksTop;
        assetPandaButton.Top = newQuickLinksSecondRowTop;
        meridianButton.Top = newQuickLinksSecondRowTop;
        flightAwareButton.Top = newQuickLinksSecondRowTop;
        logsButton.Top = newQuickLinksSecondRowTop;
        PlaceCopyLinkButtons(); // v7.11.3: the Copy tab links follow the quick-link row

        LayoutStatusDots();

        _currentMainClientSize = targetSize;
        if (_uiMode == UiMode.Main)
        {
            SetClientArea(targetSize);
        }

        LayoutStatusRow();
    }

    private void LayoutStatusRow()
    {
        if (!mainPanel.Visible)
        {
            return;
        }

        int margin = ScaleLogical(10);
        int dotTop = quickbaseStatusDot.Top;
        int dotHeight = quickbaseStatusDot.Height;
        int dotMid = dotTop + dotHeight / 2;

        var pingText = string.IsNullOrWhiteSpace(pingTimeLabel.Text) ? " " : pingTimeLabel.Text;
        var pingSize = TextRenderer.MeasureText(pingText, pingTimeLabel.Font);
        int pingTop = dotMid - pingTimeLabel.Height / 2;
        int pingLeft = quickbaseStatusDot.Left - pingSize.Width - ScaleLogical(8);

        int statusHeight = TextRenderer.MeasureText("Ag", statusLabel.Font).Height;
        statusLabel.Height = statusHeight;
        int maxStatusWidth = Math.Max(ScaleLogical(40), pingLeft - margin);
        statusLabel.Width = maxStatusWidth;

        int statusTop = dotMid - statusLabel.Height / 2;
        statusLabel.Top = statusTop;
        statusLabel.Left = margin;

        if (pingLeft < statusLabel.Right + ScaleLogical(8))
        {
            pingLeft = statusLabel.Right + ScaleLogical(8);
        }
        pingTimeLabel.Top = pingTop;
        pingTimeLabel.Left = pingLeft;
    }

    private void LayoutStatusDots()
    {
        int dotSize = ScaleLogical(DesignStatusDotSize);
        var size = new Size(dotSize, dotSize);
        if (quickbaseStatusDot.Size != size) quickbaseStatusDot.Size = size;
        if (assetStatusDot.Size != size) assetStatusDot.Size = size;

        int dotTop = credentialsButton.Top + (credentialsButton.Height - dotSize) / 2;
        int assetLeft = credentialsButton.Left - dotSize - ScaleLogical(DesignStatusDotSettingsGap);
        int qbLeft = assetLeft - dotSize - ScaleLogical(DesignStatusDotGap);

        quickbaseStatusDot.Location = new Point(qbLeft, dotTop);
        assetStatusDot.Location = new Point(assetLeft, dotTop);
        ApplyStatusDotShape();
    }

    private const int DesignTabBarH = 28;
    private const int DesignStatusDotSize = 12;
    private const int DesignStatusDotGap = 4;
    private const int DesignStatusDotSettingsGap = 6;
    private const int DesignCredentialsBaseY = 262;
    private const int DesignQuickLinksBaseY = 190;
    private const int DesignQuickLinksSecondRowBaseY = 228;
    private int TabBarH => ScaleLogical(DesignTabBarH);
    private int LayoutMarginPx => ScaleLogical(LayoutMargin);

    private void InitializeScaledSizes()
    {
        _mainFullClientSize = ScaleSize(DesignMainFullSize) + new Size(0, TabBarH);
        _mainCompactClientSize = ScaleSize(DesignMainCompactSize) + new Size(0, TabBarH);
        _settingsClientSize = ScaleSize(DesignSettingsSize) + new Size(0, TabBarH);
        _contentRight = _mainFullClientSize.Width - LayoutMarginPx;
        _credentialsBaseY = ScaleLogical(DesignCredentialsBaseY);
        _quickLinksBaseY = ScaleLogical(DesignQuickLinksBaseY);
        _quickLinksSecondRowBaseY = ScaleLogical(DesignQuickLinksSecondRowBaseY);
        _quickLinksRowSpacing = Math.Max(0, _quickLinksSecondRowBaseY - _quickLinksBaseY);
    }

    private void ApplyDpiChangedLayout()
    {
        LoadQuickbaseIcon();
        LoadAssetPandaIcon();
        LoadFlightAwareIcon();
        LoadMeridianIcon();
        ApplyQuickbaseIcons();
        ApplyAssetPandaIcon();
        ApplyFlightAwareIcon();
        ApplyMeridianIcon();
        LoadCopyLinkIcons();   // v7.11.4
        ApplyCopyLinkIcons();

        InitializeScaledSizes();
        if (_tabStrip is not null)
        {
            _tabStrip.Height = TabBarH;
        }

        if (_uiMode == UiMode.Main)
        {
            _currentMainClientSize = Size.Empty;
            ApplyMainLayout(ShouldUseCompactMainLayout());
        }
        else
        {
            ShowMode(_uiMode);
        }
    }

    private Size ScaleSize(Size designSize) =>
        new(ScaleLogical(designSize.Width), ScaleLogical(designSize.Height));

    private int ScaleLogical(int value) =>
        (int)Math.Ceiling(value * DeviceDpi / 96f);

    private void MakeStatusDotsCircular()
    {
        ApplyStatusDotShape(); // v7.11.7: painted circles, see Form1.StatusDots.cs
        UpdateAssistantIndicators();
    }
}
