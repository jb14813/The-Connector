using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    private void LoadSettings()
    {
        SettingsStore.CleanLegacyCredentials();
        CredentialStore.MigrateFromFile();

        var settings = SettingsStore.Load();
        var paths = PathsStore.Load();

        _minimizeToTray = settings.MinimizeToTray;
        _mapAllDrives = settings.MapAllDrives;
        _rdpSmartSizing = settings.RdpSmartSizing;
        _rdpClipboardEnabled = settings.RdpClipboard;
        _rdpAutoReconnect = settings.RdpAutoReconnect;
        _rdpResolutionKey = settings.RdpResolutionKey ?? "auto";
        _rdpExtraFolders.Clear();
        _rdpExtraFolders.AddRange(settings.ExtraFolders);
        _ftpLocalPath = paths.FtpLocalPath;
        _ccsFtpLocalPath = paths.CcsFtpLocalPath;
        _ftpEnsureTailFolder = settings.FtpEnsureTailFolder;
        _ftpCreateDailyFolders = settings.FtpCreateDailyFolders;
        _logMaxSizeMB = settings.LogMaxSizeMB;
        _logMaxBackups = settings.LogMaxBackups;
        _logErrorBackups = settings.LogErrorBackups;
        _logLevel = settings.LogLevel ?? "info";
        _readyChimePath = string.IsNullOrWhiteSpace(settings.ReadyChimePath) ? null : settings.ReadyChimePath;
        _troubleChimePath = string.IsNullOrWhiteSpace(settings.TroubleChimePath) ? null : settings.TroubleChimePath;
        _updateCheckOnStartup = settings.UpdateCheckOnStartup;
        _dailyUpdateCheck = settings.DailyUpdateCheck;
        // Push the loaded caps into NetLog. Writers created before this call
        // (e.g. any log line emitted during SettingsStore.Load itself) used the
        // built-in defaults; they pick up the new caps on their next rotation
        // check via ApplyConfig updating their writable fields in place.
        NetLog.ApplyConfig(_logMaxSizeMB, _logMaxBackups, _logErrorBackups, _logLevel);

        _csvPathOverride = string.IsNullOrWhiteSpace(paths.CsvPath) ? null : paths.CsvPath;
        _installerPathOverride = string.IsNullOrWhiteSpace(paths.InstallerPath) ? null : paths.InstallerPath;
        AppPaths.SetPathOverrides(_csvPathOverride, _installerPathOverride);

        foreach (var ctx in _contexts)
            ctx.UpdateSettings(BuildCurrentSettings());

        // If no CSV override was provided, attempt to derive one from the installer location (common network share layout).
        if (string.IsNullOrWhiteSpace(_csvPathOverride))
        {
            var derived = AppPaths.TryGetCsvNearInstaller();
            if (!string.IsNullOrWhiteSpace(derived))
            {
                _csvPathOverride = derived;
                AppPaths.SetPathOverrides(_csvPathOverride, _installerPathOverride);
                PathsStore.Save(new PathsData(_csvPathOverride, _installerPathOverride, _ftpLocalPath, _ccsFtpLocalPath));
            }
        }

        // Seed the retry-path tracker after _installerPathOverride is final
        // (including the derived-CSV branch above) so the FIRST save after
        // launch never sees a phantom null→value change and fires a spurious retry.
        _lastRetriedInstallerPath = _installerPathOverride;

        LoadAssistantUi();
    }

    private void SaveSettings()
    {
        // Don't overwrite the real config with fallback defaults from a transient
        // read failure at startup — this would permanently reset user preferences.
        // Retry the load so a transient startup failure doesn't permanently disable saves.
        if (SettingsStore.LoadFellBackToDefaults)
            SettingsStore.Load();
        if (PathsStore.LoadFellBackToDefaults)
            PathsStore.Load();
        if (SettingsStore.LoadFellBackToDefaults || PathsStore.LoadFellBackToDefaults)
        {
            AssistantLogger.Warn("SaveSettings skipped — config file still unreadable");
            return;
        }
        try
        {
            SettingsStore.SaveKeepingLastUpdateCheckDate(new SettingsData(
                _minimizeToTray,
                _mapAllDrives,
                new List<string>(_rdpExtraFolders),
                _rdpSmartSizing,
                _rdpClipboardEnabled,
                _rdpAutoReconnect,
                _rdpResolutionKey,
                _ftpEnsureTailFolder,
                _ftpCreateDailyFolders,
                _logMaxSizeMB,
                _logMaxBackups,
                _logErrorBackups,
                _logLevel,
                _readyChimePath,
                _troubleChimePath,
                _updateCheckOnStartup,
                _dailyUpdateCheck,
                // Placeholder — SaveKeepingLastUpdateCheckDate replaces it with the
                // on-disk stamp ATOMICALLY under the save lock. Reading it here
                // (read-then-save) would race the scheduler's background stamp and
                // could roll back today's date, re-prompting same-day (review P1).
                LastUpdateCheckDate: null));
            PathsStore.Save(new PathsData(
                _csvPathOverride,
                _installerPathOverride,
                _ftpLocalPath,
                _ccsFtpLocalPath));
            foreach (var ctx in _contexts)
                ctx.UpdateSettings(BuildCurrentSettings());

            // Retry ONLY when the installer path actually changed this session —
            // RunRetryCheck deliberately bypasses the toggles/date gate, so a
            // generic settings save (any checkbox) must never reach it.
            if (!_isExiting
                && !string.Equals(_installerPathOverride, _lastRetriedInstallerPath, StringComparison.OrdinalIgnoreCase))
            {
                _lastRetriedInstallerPath = _installerPathOverride;
                _startupModule.RetryUpdateCheck();
            }
        }
        catch (Exception ex)
        {
            Services.AssistantLogger.Error("Failed to save settings", ex);
        }
    }

    private void LoadSettingsUi()
    {
        _loadingSettingsUi = true;
        try
        {
            trayToggleCheckBox.Checked = _minimizeToTray;
            startupUpdateCheckBox.Checked = _updateCheckOnStartup;
            dailyUpdateCheckBox.Checked = _dailyUpdateCheck;
            rdpMapDrivesCheckBox.Checked = _mapAllDrives;
            rdpSmartSizingCheckBox.Checked = _rdpSmartSizing;
            rdpClipboardCheckBox.Checked = _rdpClipboardEnabled;
            rdpReconnectCheckBox.Checked = _rdpAutoReconnect;
            SetRdpResolutionSelection(_rdpResolutionKey);
        }
        finally { _loadingSettingsUi = false; }

        ToggleFolderControls(!_mapAllDrives);
        rdpMapFoldersListBox.Items.Clear();
        foreach (var path in _rdpExtraFolders)
        {
            rdpMapFoldersListBox.Items.Add(path);
        }
        ftpLocalPathBox.Text = _ftpLocalPath ?? string.Empty;
        csvPathBox.Text = string.IsNullOrWhiteSpace(_csvPathOverride) ? AppPaths.DefaultCsvPath : _csvPathOverride;
        RefreshChimePathDisplay(ChimeSlot.Ready);
        RefreshChimePathDisplay(ChimeSlot.Trouble);
    }

    private void LoadFtpSettingsUi()
    {
        _loadingSettingsUi = true;
        try
        {
            ftpLocalPathBox.Text = _ftpLocalPath ?? string.Empty;
            ccsFtpLocalPathBox.Text = _ccsFtpLocalPath ?? string.Empty;
            ftpEnsureTailCheckBox.Checked = _ftpEnsureTailFolder;
            ftpCreateDailyCheckBox.Checked = _ftpCreateDailyFolders;
        }
        finally { _loadingSettingsUi = false; }
    }

    private void SyncCsvPathFromTextbox()
    {
        var path = csvPathBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            _csvPathOverride = null;
        }
        else
        {
            _csvPathOverride = path;
        }

        AppPaths.SetPathOverrides(_csvPathOverride, _installerPathOverride);
        RefreshCopyInventoryNow(); // v7.9.2: sibling copy_station_info.csv follows the new root
    }

    private void SyncFtpLocalPathFromTextbox()
    {
        var path = ftpLocalPathBox.Text?.Trim();
        _ftpLocalPath = string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private void SyncCcsFtpLocalPathFromTextbox()
    {
        var path = ccsFtpLocalPathBox.Text?.Trim();
        _ccsFtpLocalPath = string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private void RefreshChimePathDisplay(ChimeSlot slot)
    {
        string? path = slot == ChimeSlot.Ready ? _readyChimePath : _troubleChimePath;
        var box = slot == ChimeSlot.Ready ? readyChimePathBox : troubleChimePathBox;
        if (string.IsNullOrWhiteSpace(path))
        {
            box.Text = "Default";
            // Empty tooltip + null setting clears any prior hover text.
            _copyToolTip.SetToolTip(box, string.Empty);
        }
        else
        {
            box.Text = Path.GetFileName(path);
            // Full path is too long for the read-only box; show it on hover.
            _copyToolTip.SetToolTip(box, path);
        }
    }

    private string? OpenWavPicker(string? currentPath)
    {
        using var dialog = new OpenFileDialog();
        dialog.Filter = "Wave files (*.wav)|*.wav";
        dialog.Title = "Select a custom chime";

        // Seed InitialDirectory from the current path's folder if it still
        // exists; otherwise fall back to C:\Windows\Media when present;
        // otherwise let Windows pick its default. Stripped-down Windows
        // SKUs (Server Core, hardened images) may not ship the Media
        // folder — falling back gracefully avoids a confusing empty
        // dialog.
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            var dir = Path.GetDirectoryName(currentPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                dialog.InitialDirectory = dir;
                dialog.FileName = Path.GetFileName(currentPath);
            }
        }
        if (string.IsNullOrWhiteSpace(dialog.InitialDirectory)
            && Directory.Exists(@"C:\Windows\Media"))
        {
            dialog.InitialDirectory = @"C:\Windows\Media";
        }

        return dialog.ShowDialog() == DialogResult.OK ? dialog.FileName : null;
    }

    private void ReadyChimeChangeButton_Click(object? sender, EventArgs e)
        => HandleChimeChangeClick(ChimeSlot.Ready);

    private void ReadyChimeTestButton_Click(object? sender, EventArgs e)
        => _soundModule.PlayChime(ChimeSlot.Ready);

    private void ReadyChimeClearButton_Click(object? sender, EventArgs e)
        => HandleChimeClearClick(ChimeSlot.Ready);

    private void TroubleChimeChangeButton_Click(object? sender, EventArgs e)
        => HandleChimeChangeClick(ChimeSlot.Trouble);

    private void TroubleChimeTestButton_Click(object? sender, EventArgs e)
        => _soundModule.PlayChime(ChimeSlot.Trouble);

    private void TroubleChimeClearButton_Click(object? sender, EventArgs e)
        => HandleChimeClearClick(ChimeSlot.Trouble);

    private void HandleChimeChangeClick(ChimeSlot slot)
    {
        string? currentPath = slot == ChimeSlot.Ready ? _readyChimePath : _troubleChimePath;
        var picked = OpenWavPicker(currentPath);
        if (picked is null) return;   // user cancelled — leave state untouched

        if (!_soundModule.TrySetChime(slot, picked, out var err))
        {
            // TrySetChime rejected the pick (bad extension, missing file,
            // bad WAV header, IO error). Prior cached player is unchanged
            // because AssignSlot only runs on the success path. Inform
            // the user and abort the persist.
            _messagingModule.ShowInfo("Couldn't load chime", $"Couldn't load this WAV: {err}");
            return;
        }

        // Success: update Form1 state, persist, refresh display.
        if (slot == ChimeSlot.Ready) _readyChimePath = picked;
        else                         _troubleChimePath = picked;
        SaveSettings();
        RefreshChimePathDisplay(slot);
    }

    private void HandleChimeClearClick(ChimeSlot slot)
    {
        _soundModule.ClearChime(slot);
        if (slot == ChimeSlot.Ready) _readyChimePath = null;
        else                         _troubleChimePath = null;
        SaveSettings();
        RefreshChimePathDisplay(slot);
    }

    private void TrayToggleCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _minimizeToTray = trayToggleCheckBox.Checked;
        SaveSettings();
    }

    private void StartupUpdateCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return; // programmatic load, not a user change
        _updateCheckOnStartup = startupUpdateCheckBox.Checked;
        // SaveSettings persists the flag only — its internal update-check retry
        // is path-change-gated (_lastRetriedInstallerPath), so toggling this
        // checkbox can never itself fire an update check.
        SaveSettings(); // immediate persist, matching every other toggle
    }

    private void DailyUpdateCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _dailyUpdateCheck = dailyUpdateCheckBox.Checked;
        // SaveSettings persists the flag only — its internal update-check retry
        // is path-change-gated (_lastRetriedInstallerPath), so toggling this
        // checkbox can never itself fire an update check.
        SaveSettings();
    }

    private void RdpMapDrivesCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _mapAllDrives = rdpMapDrivesCheckBox.Checked;
        ToggleFolderControls(!_mapAllDrives);
        SaveSettings();
    }

    private void RdpSmartSizingCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _rdpSmartSizing = rdpSmartSizingCheckBox.Checked;
        SaveSettings();
    }

    private void RdpClipboardCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _rdpClipboardEnabled = rdpClipboardCheckBox.Checked;
        SaveSettings();
    }

    private void RdpReconnectCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _rdpAutoReconnect = rdpReconnectCheckBox.Checked;
        SaveSettings();
    }

    private void RdpResolutionComboBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressRdpResolutionEvent) return;
        if (_loadingSettingsUi) return;

        var index = rdpResolutionComboBox.SelectedIndex;
        if (index < 0 || index >= _rdpResOptions.Length)
        {
            return;
        }

        _rdpResolutionKey = _rdpResOptions[index].Key;
        SaveSettings();
    }

    private void FtpEnsureTailCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _ftpEnsureTailFolder = ftpEnsureTailCheckBox.Checked;
        if (!_ftpEnsureTailFolder && ftpCreateDailyCheckBox.Checked)
        {
            ftpCreateDailyCheckBox.Checked = false;
        }

        SaveSettings();
    }

    private void FtpCreateDailyCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loadingSettingsUi) return;
        _ftpCreateDailyFolders = ftpCreateDailyCheckBox.Checked;
        if (_ftpCreateDailyFolders && !ftpEnsureTailCheckBox.Checked)
        {
            ftpEnsureTailCheckBox.Checked = true;
        }

        SaveSettings();
    }

    private void CsvPathBox_Leave(object? sender, EventArgs e)
    {
        SyncCsvPathFromTextbox();
        SaveSettings();
    }

    private void FtpLocalPathBox_Leave(object? sender, EventArgs e)
    {
        // When ftpPanel hides (user clicked Back), WinForms transfers focus away
        // from this TextBox and fires Leave. Calling SaveSettings in that path
        // triggers a reentrant chain: SaveSettings → ctx.UpdateSettings →
        // PublishSnapshot → StateChanged → UpdateSessionButtons → ActiveControl=null
        // — a second focus change inside a focus change, which corrupts WinForms'
        // internal focus tracking and crashes on the next user interaction.
        // The values haven't changed (LoadFtpSettingsUi set them from the fields),
        // so skipping the save during hide is both safe and necessary.
        if (!ftpPanel.Visible) return;
        SyncFtpLocalPathFromTextbox();
        SaveSettings();
    }

    private void CcsFtpLocalPathBox_Leave(object? sender, EventArgs e)
    {
        if (!ftpPanel.Visible) return;
        SyncCcsFtpLocalPathFromTextbox();
        SaveSettings();
    }

    private void CsvBrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog();
        dialog.Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*";
        dialog.Title = "Select aircraft_ip_report.csv";
        dialog.FileName = Path.GetFileName(AppPaths.DefaultCsvPath);
        var initialDir = Path.GetDirectoryName(string.IsNullOrWhiteSpace(_csvPathOverride) ? AppPaths.DefaultCsvPath : _csvPathOverride);
        if (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir))
        {
            dialog.InitialDirectory = initialDir;
        }

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            csvPathBox.Text = dialog.FileName;
            _csvPathOverride = dialog.FileName;
            AppPaths.SetPathOverrides(_csvPathOverride, _installerPathOverride);
            RefreshCopyInventoryNow(); // v7.9.2
            SaveSettings();
        }
    }

    private void FtpLocalBrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog();
        if (!string.IsNullOrWhiteSpace(_ftpLocalPath) && Directory.Exists(_ftpLocalPath))
        {
            dialog.SelectedPath = _ftpLocalPath;
        }

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            ftpLocalPathBox.Text = dialog.SelectedPath;
            SyncFtpLocalPathFromTextbox();
            SaveSettings();
        }
    }

    private void CcsFtpLocalBrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog();
        if (!string.IsNullOrWhiteSpace(_ccsFtpLocalPath) && Directory.Exists(_ccsFtpLocalPath))
        {
            dialog.SelectedPath = _ccsFtpLocalPath;
        }

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            ccsFtpLocalPathBox.Text = dialog.SelectedPath;
            SyncCcsFtpLocalPathFromTextbox();
            SaveSettings();
        }
    }

    private void ToggleFolderControls(bool enabled)
    {
        rdpMapFoldersLabel.Enabled = enabled;
        rdpMapFoldersListBox.Enabled = enabled;
        rdpAddFolderButton.Enabled = enabled;
        rdpRemoveFolderButton.Enabled = enabled;
    }

    private void RdpAddFolderButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog();
        if (dialog.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            if (!_rdpExtraFolders.Contains(dialog.SelectedPath, StringComparer.OrdinalIgnoreCase))
            {
                _rdpExtraFolders.Add(dialog.SelectedPath);
                rdpMapFoldersListBox.Items.Add(dialog.SelectedPath);
                SaveSettings();
            }
        }
    }

    private void RdpRemoveFolderButton_Click(object? sender, EventArgs e)
    {
        var selected = rdpMapFoldersListBox.SelectedItem as string;
        if (!string.IsNullOrWhiteSpace(selected))
        {
            _rdpExtraFolders.RemoveAll(x => x.Equals(selected, StringComparison.OrdinalIgnoreCase));
            rdpMapFoldersListBox.Items.Remove(selected);
            SaveSettings();
        }
    }

    private void SettingsBackButton_Click(object? sender, EventArgs e)
    {
        ShowMode(UiMode.Main);
    }

    private void FtpBackButton_Click(object? sender, EventArgs e)
    {
        ShowMode(UiMode.Main);
    }

    private async void CheckForUpdatesButton_Click(object? sender, EventArgs e)
    {
        checkForUpdatesButton.Enabled = false;
        var originalText = checkForUpdatesButton.Text;
        checkForUpdatesButton.Text = "Checking...";
        try
        {
            var result = await _startupModule.CheckForUpdateNowAsync(
                _installerPathOverride, _appLifetimeCts.Token);
            ShowUpdateCheckResult(result);
        }
        catch (OperationCanceledException)
        {
            // Form closing / app shutdown — no popup, no log.
        }
        finally
        {
            checkForUpdatesButton.Text = originalText;
            checkForUpdatesButton.Enabled = true;
        }
    }

    private void ShowUpdateCheckResult(UpdateCheckResult result)
    {
        switch (result.Outcome)
        {
            case UpdateCheckOutcome.UpToDate:
                _messagingModule.ShowInfo("No update available",
                    $"You're running the latest version (v{result.LocalVersion}).");
                break;
            case UpdateCheckOutcome.UpdateLaunched:
                // Installer's own YesNo prompt takes over from here.
                break;
            case UpdateCheckOutcome.NotConfigured:
                _messagingModule.ShowInfo("Update source not configured",
                    "No installer path is set. Reinstall from the network share to enable updates.");
                break;
            case UpdateCheckOutcome.RemoteUnreachable:
                _messagingModule.ShowInfo("Update source unreachable",
                    "Couldn't reach the update share. Check VPN/network and try again.");
                break;
            case UpdateCheckOutcome.InstallerMissing:
                _messagingModule.ShowInfo("Update source incomplete",
                    "The update share is missing the installer. Contact IT.");
                break;
            case UpdateCheckOutcome.SignatureInvalid:
                _messagingModule.ShowError("Update rejected",
                    "The remote installer's signature is invalid. Update blocked for safety.");
                break;
            case UpdateCheckOutcome.SignerMismatch:
                _messagingModule.ShowError("Update rejected",
                    "The remote installer could not be verified as the same publisher as this app. Update blocked for safety.");
                break;
            case UpdateCheckOutcome.LaunchFailed:
                _messagingModule.ShowError("Couldn't start installer",
                    result.Detail ?? "Unable to launch the installer.");
                break;
            case UpdateCheckOutcome.UnknownError:
                _messagingModule.ShowError("Update check failed",
                    "An unexpected error occurred. See logs for details.");
                break;
        }
    }
}
