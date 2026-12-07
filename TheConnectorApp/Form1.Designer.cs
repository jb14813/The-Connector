using System.Windows.Forms;

namespace TheConnectorApp;

partial class Form1
{
    /// <summary>
    ///  Required designer variable.
    /// </summary>
    private System.ComponentModel.IContainer components = null;

    /// <summary>
    ///  Clean up any resources being used.
    /// </summary>
    /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                // FormClosing cancels first and tears down every token consumer.
                // Also cancel here for programmatic Dispose paths that do not run
                // the normal close sequence, then release source-owned resources.
                try { _appLifetimeCts.Cancel(); }
                catch (ObjectDisposedException) { }
                DisposeOwnedResources(cleanupTempArtifacts: false);
                _appLifetimeCts.Dispose();
                components?.Dispose();
            }
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                _applicationIcon?.Dispose();
                _applicationIcon = null;
            }
        }
    }

    #region Windows Form Designer generated code

    /// <summary>
    ///  Required method for Designer support - do not modify
    ///  the contents of this method with the code editor.
    /// </summary>
    private void InitializeComponent()
    {
        this.components = new System.ComponentModel.Container();
        this.mainPanel = new System.Windows.Forms.Panel();
        this.searchLabel = new System.Windows.Forms.Label();
        this.searchBox = new System.Windows.Forms.TextBox();
        this.searchClearButton = new System.Windows.Forms.Button();
        this.tailLabel = new System.Windows.Forms.Label();
        this.tailDropdown = new System.Windows.Forms.ComboBox();
        this.tailRefreshButton = new System.Windows.Forms.Button();
        this.tailEditBox = new System.Windows.Forms.TextBox();
        this.serialEditBox = new System.Windows.Forms.TextBox();
        this.snPrefixLabel = new System.Windows.Forms.Label();
        this.ipLabel = new System.Windows.Forms.Label();
        this.ipBox = new System.Windows.Forms.TextBox();
        this.actionButton = new System.Windows.Forms.Button();
        this.ftpButton = new System.Windows.Forms.Button();
        this.vncButton = new System.Windows.Forms.Button();
        this.sfcsButton = new System.Windows.Forms.Button();
        this.shellButton = new System.Windows.Forms.Button();
        this.routerButton = new System.Windows.Forms.Button();
        this.dplButton = new System.Windows.Forms.Button();
        this.evmxButton = new System.Windows.Forms.Button();
        this.mxoButton = new System.Windows.Forms.Button();
        this.pclButton = new System.Windows.Forms.Button();
        this.assetPandaButton = new System.Windows.Forms.Button();
        this.meridianButton = new System.Windows.Forms.Button();
        this.logsButton = new System.Windows.Forms.Button();
        this.flightAwareButton = new System.Windows.Forms.Button();
        this.quickbaseStatusDot = new System.Windows.Forms.Panel();
        this.assetStatusDot = new System.Windows.Forms.Panel();
        this.ccsFtpButton = new System.Windows.Forms.Button();
        this.ccsShellButton = new System.Windows.Forms.Button();
        this.ccsRebootButton = new System.Windows.Forms.Button();
        this.sfcsRebootButton = new System.Windows.Forms.Button();
        this.shutdownButton = new System.Windows.Forms.Button();
        this.rebootButton = new System.Windows.Forms.Button();
        this.usernameLabel = new System.Windows.Forms.Label();
        this.usernameBox = new System.Windows.Forms.TextBox();
        this.passwordLabel = new System.Windows.Forms.Label();
        this.passwordBox = new System.Windows.Forms.TextBox();
        this.ccsUsernameLabel = new System.Windows.Forms.Label();
        this.ccsUsernameBox = new System.Windows.Forms.TextBox();
        this.ccsPasswordLabel = new System.Windows.Forms.Label();
        this.ccsPasswordBox = new System.Windows.Forms.TextBox();
        this.statusLabel = new System.Windows.Forms.Label();
        this.pingTimeLabel = new System.Windows.Forms.Label();
        this.credentialsButton = new System.Windows.Forms.Button();
        this.credentialPanel = new System.Windows.Forms.Panel();
        this.rdpPasswordBox = new System.Windows.Forms.TextBox();
        this.rdpPasswordLabel = new System.Windows.Forms.Label();
        this.rdpUsernameBox = new System.Windows.Forms.TextBox();
        this.rdpUsernameLabel = new System.Windows.Forms.Label();
        this.credentialSaveButton = new System.Windows.Forms.Button();
        this.rdpPanel = new System.Windows.Forms.Panel();
        this.rdpReconnectCheckBox = new System.Windows.Forms.CheckBox();
        this.rdpClipboardCheckBox = new System.Windows.Forms.CheckBox();
        this.rdpResolutionComboBox = new System.Windows.Forms.ComboBox();
        this.rdpResolutionLabel = new System.Windows.Forms.Label();
        this.rdpSmartSizingCheckBox = new System.Windows.Forms.CheckBox();
        this.rdpBackButton = new System.Windows.Forms.Button();
        this.rdpHeaderLabel = new System.Windows.Forms.Label();
        this.settingsPanel = new System.Windows.Forms.Panel();
        this.ftpPanel = new System.Windows.Forms.Panel();
        this.createStartMenuShortcutButton = new System.Windows.Forms.Button();
        this.createDesktopShortcutButton = new System.Windows.Forms.Button();
        this.ftpEnsureTailCheckBox = new System.Windows.Forms.CheckBox();
        this.ftpCreateDailyCheckBox = new System.Windows.Forms.CheckBox();
        this.ftpHeaderLabel = new System.Windows.Forms.Label();
        this.rdpMapDrivesCheckBox = new System.Windows.Forms.CheckBox();
        this.rdpMapFoldersLabel = new System.Windows.Forms.Label();
        this.rdpMapFoldersListBox = new System.Windows.Forms.ListBox();
        this.rdpAddFolderButton = new System.Windows.Forms.Button();
        this.rdpRemoveFolderButton = new System.Windows.Forms.Button();
        this.trayToggleCheckBox = new System.Windows.Forms.CheckBox();
        this.startupUpdateCheckBox = new System.Windows.Forms.CheckBox();
        this.dailyUpdateCheckBox = new System.Windows.Forms.CheckBox();
        this.ftpLocalPathLabel = new System.Windows.Forms.Label();
        this.ftpLocalPathBox = new System.Windows.Forms.TextBox();
        this.ftpLocalBrowseButton = new System.Windows.Forms.Button();
        this.ccsFtpLocalPathLabel = new System.Windows.Forms.Label();
        this.ccsFtpLocalPathBox = new System.Windows.Forms.TextBox();
        this.ccsFtpLocalBrowseButton = new System.Windows.Forms.Button();
        this.csvPathLabel = new System.Windows.Forms.Label();
        this.csvPathBox = new System.Windows.Forms.TextBox();
        this.csvBrowseButton = new System.Windows.Forms.Button();
        this.checkForUpdatesButton = new System.Windows.Forms.Button();
        this.settingsHeaderLabel = new System.Windows.Forms.Label();
        this.settingsBackButton = new System.Windows.Forms.Button();
        this.readyChimeLabel = new System.Windows.Forms.Label();
        this.readyChimePathBox = new System.Windows.Forms.TextBox();
        this.readyChimeChangeButton = new System.Windows.Forms.Button();
        this.readyChimeTestButton = new System.Windows.Forms.Button();
        this.readyChimeClearButton = new System.Windows.Forms.Button();
        this.troubleChimeLabel = new System.Windows.Forms.Label();
        this.troubleChimePathBox = new System.Windows.Forms.TextBox();
        this.troubleChimeChangeButton = new System.Windows.Forms.Button();
        this.troubleChimeTestButton = new System.Windows.Forms.Button();
        this.troubleChimeClearButton = new System.Windows.Forms.Button();
        this.ftpBackButton = new System.Windows.Forms.Button();
        this.pingTimer = new System.Windows.Forms.Timer(this.components);
        this.animationTimer = new System.Windows.Forms.Timer(this.components);
        this.readyMonitorTimer = new System.Windows.Forms.Timer(this.components);
        this.mainPanel.SuspendLayout();
        this.credentialPanel.SuspendLayout();
        this.rdpPanel.SuspendLayout();
        this.settingsPanel.SuspendLayout();
        this.ftpPanel.SuspendLayout();
        this.Resize += new System.EventHandler(this.Form1_Resize);
        this.SuspendLayout();
        // 
        // mainPanel
        // 
        this.mainPanel.Controls.Add(this.searchLabel);
        this.mainPanel.Controls.Add(this.searchBox);
        this.mainPanel.Controls.Add(this.searchClearButton);
        this.mainPanel.Controls.Add(this.tailLabel);
        this.mainPanel.Controls.Add(this.tailDropdown);
        this.mainPanel.Controls.Add(this.tailRefreshButton);
        this.mainPanel.Controls.Add(this.tailEditBox);
        this.mainPanel.Controls.Add(this.serialEditBox);
        this.mainPanel.Controls.Add(this.snPrefixLabel);
        this.mainPanel.Controls.Add(this.ipLabel);
        this.mainPanel.Controls.Add(this.ipBox);
        this.mainPanel.Controls.Add(this.actionButton);
        this.mainPanel.Controls.Add(this.routerButton);
        this.mainPanel.Controls.Add(this.ftpButton);
        this.mainPanel.Controls.Add(this.vncButton);
        this.mainPanel.Controls.Add(this.sfcsButton);
        this.mainPanel.Controls.Add(this.shellButton);
        this.mainPanel.Controls.Add(this.dplButton);
        this.mainPanel.Controls.Add(this.evmxButton);
        this.mainPanel.Controls.Add(this.mxoButton);
        this.mainPanel.Controls.Add(this.pclButton);
        this.mainPanel.Controls.Add(this.logsButton);
        this.mainPanel.Controls.Add(this.flightAwareButton);
        this.mainPanel.Controls.Add(this.meridianButton);
        this.mainPanel.Controls.Add(this.assetPandaButton);
        this.mainPanel.Controls.Add(this.quickbaseStatusDot);
        this.mainPanel.Controls.Add(this.assetStatusDot);
        this.mainPanel.Controls.Add(this.ccsFtpButton);
        this.mainPanel.Controls.Add(this.ccsShellButton);
        this.mainPanel.Controls.Add(this.ccsRebootButton);
        this.mainPanel.Controls.Add(this.sfcsRebootButton);
        this.mainPanel.Controls.Add(this.shutdownButton);
        this.mainPanel.Controls.Add(this.rebootButton);
        this.mainPanel.Controls.Add(this.pingTimeLabel);
        this.mainPanel.Controls.Add(this.statusLabel);
        this.mainPanel.Controls.Add(this.credentialsButton);
        this.mainPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.mainPanel.Location = new System.Drawing.Point(0, 0);
        this.mainPanel.Name = "mainPanel";
        this.mainPanel.Size = new System.Drawing.Size(529, 304);
        this.mainPanel.TabIndex = 0;
        // 
        // searchLabel
        // 
        this.searchLabel.AutoSize = true;
        this.searchLabel.Location = new System.Drawing.Point(10, 18);
        this.searchLabel.Name = "searchLabel";
        this.searchLabel.Size = new System.Drawing.Size(42, 15);
        this.searchLabel.TabIndex = 0;
        this.searchLabel.Text = "Search";
        // 
        // searchBox
        // 
        this.searchBox.Location = new System.Drawing.Point(70, 14);
        this.searchBox.Name = "searchBox";
        this.searchBox.Size = new System.Drawing.Size(410, 23);
        this.searchBox.TabIndex = 0;
        this.searchBox.TextChanged += new System.EventHandler(this.SearchBox_TextChanged);
        // 
        // searchClearButton
        // 
        this.searchClearButton.Location = new System.Drawing.Point(485, 14);
        this.searchClearButton.Name = "searchClearButton";
        this.searchClearButton.Size = new System.Drawing.Size(34, 23);
        this.searchClearButton.TabIndex = 1;
        this.searchClearButton.Text = "X";
        this.searchClearButton.UseVisualStyleBackColor = true;
        this.searchClearButton.Click += new System.EventHandler(this.SearchClearButton_Click);
        // 
        // tailLabel
        // 
        this.tailLabel.AutoSize = true;
        this.tailLabel.Location = new System.Drawing.Point(10, 50);
        this.tailLabel.Name = "tailLabel";
        this.tailLabel.Size = new System.Drawing.Size(73, 15);
        this.tailLabel.TabIndex = 2;
        this.tailLabel.Text = "Tail Number";
        // 
        // tailDropdown
        // 
        this.tailDropdown.DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList;
        this.tailDropdown.FormattingEnabled = true;
        this.tailDropdown.Location = new System.Drawing.Point(90, 46);
        this.tailDropdown.Name = "tailDropdown";
        this.tailDropdown.Size = new System.Drawing.Size(390, 23);
        this.tailDropdown.TabIndex = 2;
        this.tailDropdown.SelectedIndexChanged += new System.EventHandler(this.TailDropdown_SelectedIndexChanged);
        //
        // tailRefreshButton
        // 
        this.tailRefreshButton.Location = new System.Drawing.Point(485, 46);
        this.tailRefreshButton.Name = "tailRefreshButton";
        this.tailRefreshButton.Size = new System.Drawing.Size(34, 23);
        this.tailRefreshButton.TabIndex = 3;
        this.tailRefreshButton.Text = "↻";
        this.tailRefreshButton.UseVisualStyleBackColor = true;
        this.tailRefreshButton.Click += new System.EventHandler(this.TailRefreshButton_Click);
        // tailEditBox — 2026-05-08: replaces the dropdown during edit/override mode
        this.tailEditBox.Location = new System.Drawing.Point(90, 46);
        this.tailEditBox.Name = "tailEditBox";
        this.tailEditBox.Size = new System.Drawing.Size(190, 23);
        this.tailEditBox.TabIndex = 2;
        this.tailEditBox.PlaceholderText = "Tail";
        this.tailEditBox.Visible = false;
        // serialEditBox — 2026-05-10 (v7.0.6): suffix-only digit field paired
        // with snPrefixLabel. PlaceholderText changed from "SN" to "###" to
        // communicate the digit-only contract.
        this.serialEditBox.Location = new System.Drawing.Point(315, 46);
        this.serialEditBox.Name = "serialEditBox";
        this.serialEditBox.Size = new System.Drawing.Size(165, 23);
        this.serialEditBox.TabIndex = 3;
        this.serialEditBox.PlaceholderText = "###";
        this.serialEditBox.Visible = false;
        // snPrefixLabel — 2026-05-10 (v7.0.6): non-interactive prefix shown
        // next to serialEditBox during edit / override-displayed states.
        // ForeColor uses a deliberate muted gray (96,96,96) rather than
        // SystemColors.GrayText — GrayText IS the OS disabled-text color and
        // would undo the "not disabled-looking" decision. Custom value is
        // darker than the disabled palette but lighter than full-strength
        // control text, so the label reads as muted hint rather than greyed
        // out control. TabStop=false keeps the label out of the tab order.
        this.snPrefixLabel.Location = new System.Drawing.Point(285, 49);
        this.snPrefixLabel.Name = "snPrefixLabel";
        this.snPrefixLabel.Size = new System.Drawing.Size(25, 17);
        this.snPrefixLabel.Text = "SN-";
        this.snPrefixLabel.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
        this.snPrefixLabel.AutoSize = false;
        this.snPrefixLabel.TabStop = false;
        this.snPrefixLabel.ForeColor = System.Drawing.Color.FromArgb(96, 96, 96);
        this.snPrefixLabel.Visible = false;
        // 
        // ipLabel
        // 
        this.ipLabel.AutoSize = true;
        this.ipLabel.Location = new System.Drawing.Point(10, 82);
        this.ipLabel.Name = "ipLabel";
        this.ipLabel.Size = new System.Drawing.Size(63, 15);
        this.ipLabel.TabIndex = 4;
        this.ipLabel.Text = "IP Address";
        // 
        // ipBox
        // 
        this.ipBox.Location = new System.Drawing.Point(90, 78);
        this.ipBox.Name = "ipBox";
        this.ipBox.ReadOnly = true;
        this.ipBox.Size = new System.Drawing.Size(429, 23);
        this.ipBox.TabIndex = 4;
        // 
        // actionButton
        // 
        this.actionButton.Location = new System.Drawing.Point(10, 114);
        this.actionButton.Name = "actionButton";
        this.actionButton.Size = new System.Drawing.Size(84, 30);
        this.actionButton.TabIndex = 5;
        this.actionButton.Text = "Ping";
        this.actionButton.UseVisualStyleBackColor = true;
        this.actionButton.Click += new System.EventHandler(this.ActionButton_Click);
        // 
        // routerButton
        // 
        this.routerButton.Location = new System.Drawing.Point(95, 114);
        this.routerButton.Name = "routerButton";
        this.routerButton.Size = new System.Drawing.Size(84, 30);
        this.routerButton.TabIndex = 6;
        this.routerButton.Text = "Router";
        this.routerButton.UseVisualStyleBackColor = true;
        this.routerButton.Click += new System.EventHandler(this.RouterButton_Click);
        // 
        // ftpButton
        // 
        this.ftpButton.Location = new System.Drawing.Point(180, 114);
        this.ftpButton.Name = "ftpButton";
        this.ftpButton.Size = new System.Drawing.Size(84, 30);
        this.ftpButton.TabIndex = 7;
        this.ftpButton.Text = "FTP";
        this.ftpButton.UseVisualStyleBackColor = true;
        this.ftpButton.Click += new System.EventHandler(this.FtpButton_Click);
        //
        // vncButton
        // 
        this.vncButton.Location = new System.Drawing.Point(265, 114);
        this.vncButton.Name = "vncButton";
        this.vncButton.Size = new System.Drawing.Size(84, 30);
        this.vncButton.TabIndex = 8;
        this.vncButton.Text = "VNC";
        this.vncButton.UseVisualStyleBackColor = true;
        this.vncButton.Click += new System.EventHandler(this.VncButton_Click);
        // 
        // sfcsButton
        // 
        this.sfcsButton.Location = new System.Drawing.Point(350, 114);
        this.sfcsButton.Name = "sfcsButton";
        this.sfcsButton.Size = new System.Drawing.Size(84, 30);
        this.sfcsButton.TabIndex = 9;
        this.sfcsButton.Text = "SFCS";
        this.sfcsButton.UseVisualStyleBackColor = true;
        this.sfcsButton.Click += new System.EventHandler(this.SfcsButton_Click);
        // 
        // shellButton
        // 
        this.shellButton.Location = new System.Drawing.Point(435, 114);
        this.shellButton.Name = "shellButton";
        this.shellButton.Size = new System.Drawing.Size(84, 30);
        this.shellButton.TabIndex = 10;
        this.shellButton.Text = "Shell";
        this.shellButton.UseVisualStyleBackColor = true;
        this.shellButton.Click += new System.EventHandler(this.ShellButton_Click);
        // 
        // dplButton
        // 
        this.dplButton.Location = new System.Drawing.Point(10, 190);
        this.dplButton.Name = "dplButton";
        this.dplButton.Size = new System.Drawing.Size(125, 30);
        this.dplButton.TabIndex = 17;
        this.dplButton.Text = "DPL";
        this.dplButton.UseVisualStyleBackColor = true;
        this.dplButton.Visible = false;
        this.dplButton.Click += new System.EventHandler(this.DplButton_Click);
        // 
        // evmxButton
        // 
        this.evmxButton.Location = new System.Drawing.Point(138, 190);
        this.evmxButton.Name = "evmxButton";
        this.evmxButton.Size = new System.Drawing.Size(125, 30);
        this.evmxButton.TabIndex = 18;
        this.evmxButton.Text = "EVMx";
        this.evmxButton.UseVisualStyleBackColor = true;
        this.evmxButton.Visible = false;
        this.evmxButton.Click += new System.EventHandler(this.EvmxButton_Click);
        // 
        // mxoButton
        // 
        this.mxoButton.Location = new System.Drawing.Point(266, 190);
        this.mxoButton.Name = "mxoButton";
        this.mxoButton.Size = new System.Drawing.Size(125, 30);
        this.mxoButton.TabIndex = 19;
        this.mxoButton.Text = "MxO";
        this.mxoButton.UseVisualStyleBackColor = true;
        this.mxoButton.Visible = false;
        this.mxoButton.Click += new System.EventHandler(this.MxoButton_Click);
        // 
        // pclButton
        // 
        this.pclButton.Location = new System.Drawing.Point(394, 190);
        this.pclButton.Name = "pclButton";
        this.pclButton.Size = new System.Drawing.Size(125, 30);
        this.pclButton.TabIndex = 20;
        this.pclButton.Text = "Pilot Checklist";
        this.pclButton.UseVisualStyleBackColor = true;
        this.pclButton.Visible = false;
        this.pclButton.Click += new System.EventHandler(this.PclButton_Click);
        //
        // assetPandaButton
        //
        this.assetPandaButton.Location = new System.Drawing.Point(10, 228);
        this.assetPandaButton.Name = "assetPandaButton";
        this.assetPandaButton.Size = new System.Drawing.Size(125, 30);
        this.assetPandaButton.TabIndex = 21;
        this.assetPandaButton.Text = "Asset Panda";
        this.assetPandaButton.UseVisualStyleBackColor = true;
        this.assetPandaButton.Visible = false;
        this.assetPandaButton.Click += new System.EventHandler(this.AssetPandaButton_Click);
        //
        // meridianButton
        //
        this.meridianButton.Location = new System.Drawing.Point(138, 228);
        this.meridianButton.Name = "meridianButton";
        this.meridianButton.Size = new System.Drawing.Size(125, 30);
        this.meridianButton.TabIndex = 22;
        this.meridianButton.Text = "Meridian";
        this.meridianButton.UseVisualStyleBackColor = true;
        this.meridianButton.Visible = false;
        this.meridianButton.Click += new System.EventHandler(this.MeridianButton_Click);
        //
        // logsButton
        //
        this.logsButton.Location = new System.Drawing.Point(394, 228);
        this.logsButton.Name = "logsButton";
        this.logsButton.Size = new System.Drawing.Size(125, 30);
        this.logsButton.TabIndex = 24;
        this.logsButton.Text = "Logs";
        this.logsButton.UseVisualStyleBackColor = true;
        this.logsButton.Visible = false;
        this.logsButton.Click += new System.EventHandler(this.LogsButton_Click);
        //
        // flightAwareButton
        //
        this.flightAwareButton.Location = new System.Drawing.Point(266, 228);
        this.flightAwareButton.Name = "flightAwareButton";
        this.flightAwareButton.Size = new System.Drawing.Size(125, 30);
        this.flightAwareButton.TabIndex = 23;
        this.flightAwareButton.Text = "FlightAware";
        this.flightAwareButton.UseVisualStyleBackColor = true;
        this.flightAwareButton.Visible = false;
        this.flightAwareButton.Click += new System.EventHandler(this.FlightAwareButton_Click);
        // 
        // quickbaseStatusDot
        // 
        this.quickbaseStatusDot.BackColor = System.Drawing.Color.DarkGray;
        this.quickbaseStatusDot.Location = new System.Drawing.Point(14, 270);
        this.quickbaseStatusDot.Name = "quickbaseStatusDot";
        this.quickbaseStatusDot.Size = new System.Drawing.Size(12, 12);
        this.quickbaseStatusDot.TabIndex = 31;
        // 
        // assetStatusDot
        // 
        this.assetStatusDot.BackColor = System.Drawing.Color.DarkGray;
        this.assetStatusDot.Location = new System.Drawing.Point(32, 270);
        this.assetStatusDot.Name = "assetStatusDot";
        this.assetStatusDot.Size = new System.Drawing.Size(12, 12);
        this.assetStatusDot.TabIndex = 32;
        // 
        // ccsFtpButton
        // 
        this.ccsFtpButton.Location = new System.Drawing.Point(10, 152);
        this.ccsFtpButton.Name = "ccsFtpButton";
        this.ccsFtpButton.Size = new System.Drawing.Size(84, 30);
        this.ccsFtpButton.TabIndex = 11;
        this.ccsFtpButton.Text = "CCS-FTP";
        this.ccsFtpButton.UseVisualStyleBackColor = true;
        this.ccsFtpButton.Click += new System.EventHandler(this.CcsFtpButton_Click);
        // 
        // ccsShellButton
        // 
        this.ccsShellButton.Location = new System.Drawing.Point(95, 152);
        this.ccsShellButton.Name = "ccsShellButton";
        this.ccsShellButton.Size = new System.Drawing.Size(84, 30);
        this.ccsShellButton.TabIndex = 12;
        this.ccsShellButton.Text = "CCS-Shell";
        this.ccsShellButton.UseVisualStyleBackColor = true;
        this.ccsShellButton.Click += new System.EventHandler(this.CcsShellButton_Click);
        // 
        // ccsRebootButton
        // 
        this.ccsRebootButton.Location = new System.Drawing.Point(180, 152);
        this.ccsRebootButton.Name = "ccsRebootButton";
        this.ccsRebootButton.Size = new System.Drawing.Size(84, 30);
        this.ccsRebootButton.TabIndex = 13;
        this.ccsRebootButton.Text = "CCS-Reboot";
        this.ccsRebootButton.UseVisualStyleBackColor = true;
        this.ccsRebootButton.Click += new System.EventHandler(this.CcsRebootButton_Click);
        // 
        // sfcsRebootButton
        // 
        this.sfcsRebootButton.Location = new System.Drawing.Point(265, 152);
        this.sfcsRebootButton.Name = "sfcsRebootButton";
        this.sfcsRebootButton.Size = new System.Drawing.Size(84, 30);
        this.sfcsRebootButton.TabIndex = 14;
        this.sfcsRebootButton.Text = "SFCS-Reboot";
        this.sfcsRebootButton.UseVisualStyleBackColor = true;
        this.sfcsRebootButton.Click += new System.EventHandler(this.SfcsRebootButton_Click);
        // 
        // shutdownButton
        // 
        this.shutdownButton.Location = new System.Drawing.Point(350, 152);
        this.shutdownButton.Name = "shutdownButton";
        this.shutdownButton.Size = new System.Drawing.Size(84, 30);
        this.shutdownButton.TabIndex = 15;
        this.shutdownButton.Text = "Shutdown";
        this.shutdownButton.UseVisualStyleBackColor = true;
        this.shutdownButton.Click += new System.EventHandler(this.ShutdownButton_Click);
        // 
        // rebootButton
        // 
        this.rebootButton.Location = new System.Drawing.Point(435, 152);
        this.rebootButton.Name = "rebootButton";
        this.rebootButton.Size = new System.Drawing.Size(84, 30);
        this.rebootButton.TabIndex = 16;
        this.rebootButton.Text = "Reboot";
        this.rebootButton.UseVisualStyleBackColor = true;
        this.rebootButton.Click += new System.EventHandler(this.RebootButton_Click);
        // 
        // usernameLabel
        // 
        this.usernameLabel.AutoSize = true;
        this.usernameLabel.Location = new System.Drawing.Point(20, 20);
        this.usernameLabel.Name = "usernameLabel";
        this.usernameLabel.Size = new System.Drawing.Size(58, 15);
        this.usernameLabel.TabIndex = 12;
        this.usernameLabel.Text = "SSH User";
        // 
        // usernameBox
        // 
        this.usernameBox.Location = new System.Drawing.Point(20, 40);
        this.usernameBox.Name = "usernameBox";
        this.usernameBox.Size = new System.Drawing.Size(460, 23);
        this.usernameBox.TabIndex = 0;
        this.usernameBox.Leave += new System.EventHandler(this.UsernameBox_Leave);
        // 
        // passwordLabel
        // 
        this.passwordLabel.AutoSize = true;
        this.passwordLabel.Location = new System.Drawing.Point(20, 70);
        this.passwordLabel.Name = "passwordLabel";
        this.passwordLabel.Size = new System.Drawing.Size(57, 15);
        this.passwordLabel.TabIndex = 14;
        this.passwordLabel.Text = "SSH Password";
        // 
        // passwordBox
        // 
        this.passwordBox.Location = new System.Drawing.Point(20, 90);
        this.passwordBox.Name = "passwordBox";
        this.passwordBox.Size = new System.Drawing.Size(460, 23);
        this.passwordBox.TabIndex = 1;
        this.passwordBox.UseSystemPasswordChar = true;
        this.passwordBox.Leave += new System.EventHandler(this.PasswordBox_Leave);
        // 
        // ccsUsernameLabel
        // 
        this.ccsUsernameLabel.AutoSize = true;
        this.ccsUsernameLabel.Location = new System.Drawing.Point(20, 120);
        this.ccsUsernameLabel.Name = "ccsUsernameLabel";
        this.ccsUsernameLabel.Size = new System.Drawing.Size(63, 15);
        this.ccsUsernameLabel.TabIndex = 16;
        this.ccsUsernameLabel.Text = "CCS User";
        // 
        // ccsUsernameBox
        // 
        this.ccsUsernameBox.Location = new System.Drawing.Point(20, 140);
        this.ccsUsernameBox.Name = "ccsUsernameBox";
        this.ccsUsernameBox.Size = new System.Drawing.Size(460, 23);
        this.ccsUsernameBox.TabIndex = 2;
        this.ccsUsernameBox.Leave += new System.EventHandler(this.CcsUsernameBox_Leave);
        // 
        // ccsPasswordLabel
        // 
        this.ccsPasswordLabel.AutoSize = true;
        this.ccsPasswordLabel.Location = new System.Drawing.Point(20, 170);
        this.ccsPasswordLabel.Name = "ccsPasswordLabel";
        this.ccsPasswordLabel.Size = new System.Drawing.Size(86, 15);
        this.ccsPasswordLabel.TabIndex = 18;
        this.ccsPasswordLabel.Text = "CCS Password";
        // 
        // ccsPasswordBox
        // 
        this.ccsPasswordBox.Location = new System.Drawing.Point(20, 190);
        this.ccsPasswordBox.Name = "ccsPasswordBox";
        this.ccsPasswordBox.Size = new System.Drawing.Size(460, 23);
        this.ccsPasswordBox.TabIndex = 3;
        this.ccsPasswordBox.UseSystemPasswordChar = true;
        this.ccsPasswordBox.Leave += new System.EventHandler(this.CcsPasswordBox_Leave);
        //
        // statusLabel
        //
        this.statusLabel.Anchor = ((System.Windows.Forms.AnchorStyles)((System.Windows.Forms.AnchorStyles.Bottom | System.Windows.Forms.AnchorStyles.Left)));
        this.statusLabel.AutoSize = true;
        this.statusLabel.Font = new System.Drawing.Font("Segoe UI", 9F, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Point);
        this.statusLabel.ForeColor = System.Drawing.Color.DarkGray;
        this.statusLabel.Location = new System.Drawing.Point(15, 262);
        this.statusLabel.Name = "statusLabel";
        this.statusLabel.Size = new System.Drawing.Size(0, 15);
        this.statusLabel.TabIndex = 16;
        // 
        // pingTimeLabel
        // 
        this.pingTimeLabel.Anchor = ((System.Windows.Forms.AnchorStyles)((System.Windows.Forms.AnchorStyles.Bottom | System.Windows.Forms.AnchorStyles.Left)));
        this.pingTimeLabel.AutoSize = true;
        this.pingTimeLabel.ForeColor = System.Drawing.Color.DimGray;
        this.pingTimeLabel.Location = new System.Drawing.Point(15, 302);
        this.pingTimeLabel.Name = "pingTimeLabel";
        this.pingTimeLabel.Size = new System.Drawing.Size(0, 15);
        this.pingTimeLabel.TabIndex = 22;
        this.pingTimeLabel.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
        // 
        // credentialsButton
        // 
        this.credentialsButton.Location = new System.Drawing.Point(435, 262);
        this.credentialsButton.Name = "credentialsButton";
        this.credentialsButton.Size = new System.Drawing.Size(84, 30);
        this.credentialsButton.TabIndex = 24;
        this.credentialsButton.Text = "Settings";
        this.credentialsButton.UseVisualStyleBackColor = true;
        this.credentialsButton.Click += new System.EventHandler(this.CredentialsButton_Click);
        // 
        // credentialSaveButton
        // 
        this.credentialSaveButton.Location = new System.Drawing.Point(380, 330);
        this.credentialSaveButton.Name = "credentialSaveButton";
        this.credentialSaveButton.Size = new System.Drawing.Size(100, 30);
        this.credentialSaveButton.TabIndex = 7;
        this.credentialSaveButton.Text = "Save";
        this.credentialSaveButton.UseVisualStyleBackColor = true;
        this.credentialSaveButton.Click += new System.EventHandler(this.CredentialSaveButton_Click);
        // 
        // rdpPasswordBox
        // 
        this.rdpPasswordBox.Location = new System.Drawing.Point(20, 290);
        this.rdpPasswordBox.Name = "rdpPasswordBox";
        this.rdpPasswordBox.Size = new System.Drawing.Size(460, 23);
        this.rdpPasswordBox.TabIndex = 5;
        this.rdpPasswordBox.UseSystemPasswordChar = true;
        this.rdpPasswordBox.Leave += new System.EventHandler(this.RdpPasswordBox_Leave);
        // 
        // rdpPasswordLabel
        // 
        this.rdpPasswordLabel.AutoSize = true;
        this.rdpPasswordLabel.Location = new System.Drawing.Point(20, 270);
        this.rdpPasswordLabel.Name = "rdpPasswordLabel";
        this.rdpPasswordLabel.Size = new System.Drawing.Size(85, 15);
        this.rdpPasswordLabel.TabIndex = 4;
        this.rdpPasswordLabel.Text = "RDP Password";
        // 
        // rdpUsernameBox
        // 
        this.rdpUsernameBox.Location = new System.Drawing.Point(20, 240);
        this.rdpUsernameBox.Name = "rdpUsernameBox";
        this.rdpUsernameBox.Size = new System.Drawing.Size(460, 23);
        this.rdpUsernameBox.TabIndex = 4;
        this.rdpUsernameBox.Leave += new System.EventHandler(this.RdpUsernameBox_Leave);
        // 
        // rdpUsernameLabel
        // 
        this.rdpUsernameLabel.AutoSize = true;
        this.rdpUsernameLabel.Location = new System.Drawing.Point(20, 220);
        this.rdpUsernameLabel.Name = "rdpUsernameLabel";
        this.rdpUsernameLabel.Size = new System.Drawing.Size(68, 15);
        this.rdpUsernameLabel.TabIndex = 3;
        this.rdpUsernameLabel.Text = "RDP User";
        // 
        // credentialPanel
        // 
        this.credentialPanel.Controls.Add(this.usernameLabel);
        this.credentialPanel.Controls.Add(this.usernameBox);
        this.credentialPanel.Controls.Add(this.passwordLabel);
        this.credentialPanel.Controls.Add(this.passwordBox);
        this.credentialPanel.Controls.Add(this.ccsUsernameLabel);
        this.credentialPanel.Controls.Add(this.ccsUsernameBox);
        this.credentialPanel.Controls.Add(this.ccsPasswordLabel);
        this.credentialPanel.Controls.Add(this.ccsPasswordBox);
        this.credentialPanel.Controls.Add(this.rdpPasswordBox);
        this.credentialPanel.Controls.Add(this.rdpPasswordLabel);
        this.credentialPanel.Controls.Add(this.rdpUsernameBox);
        this.credentialPanel.Controls.Add(this.rdpUsernameLabel);
        this.credentialPanel.Controls.Add(this.credentialSaveButton);
        this.credentialPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.credentialPanel.Location = new System.Drawing.Point(0, 0);
        this.credentialPanel.Name = "credentialPanel";
        this.credentialPanel.Size = new System.Drawing.Size(500, 380);
        this.credentialPanel.TabIndex = 1;
        // 
        // rdpPanel
        // 
        this.rdpPanel.Controls.Add(this.rdpReconnectCheckBox);
        this.rdpPanel.Controls.Add(this.rdpClipboardCheckBox);
        this.rdpPanel.Controls.Add(this.rdpResolutionComboBox);
        this.rdpPanel.Controls.Add(this.rdpResolutionLabel);
        this.rdpPanel.Controls.Add(this.rdpSmartSizingCheckBox);
        this.rdpPanel.Controls.Add(this.rdpBackButton);
        this.rdpPanel.Controls.Add(this.rdpHeaderLabel);
        this.rdpPanel.Controls.Add(this.rdpRemoveFolderButton);
        this.rdpPanel.Controls.Add(this.rdpAddFolderButton);
        this.rdpPanel.Controls.Add(this.rdpMapFoldersListBox);
        this.rdpPanel.Controls.Add(this.rdpMapFoldersLabel);
        this.rdpPanel.Controls.Add(this.rdpMapDrivesCheckBox);
        this.rdpPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.rdpPanel.Location = new System.Drawing.Point(0, 0);
        this.rdpPanel.Name = "rdpPanel";
        this.rdpPanel.Size = new System.Drawing.Size(500, 280);
        this.rdpPanel.TabIndex = 3;
        // 
        // settingsPanel
        // 
        this.settingsPanel.Controls.Add(this.createStartMenuShortcutButton);
        this.settingsPanel.Controls.Add(this.createDesktopShortcutButton);
        this.settingsPanel.Controls.Add(this.settingsBackButton);
        this.settingsPanel.Controls.Add(this.settingsHeaderLabel);
        this.settingsPanel.Controls.Add(this.trayToggleCheckBox);
        this.settingsPanel.Controls.Add(this.startupUpdateCheckBox);
        this.settingsPanel.Controls.Add(this.dailyUpdateCheckBox);
        this.settingsPanel.Controls.Add(this.csvPathLabel);
        this.settingsPanel.Controls.Add(this.csvPathBox);
        this.settingsPanel.Controls.Add(this.csvBrowseButton);
        this.settingsPanel.Controls.Add(this.readyChimeLabel);
        this.settingsPanel.Controls.Add(this.readyChimePathBox);
        this.settingsPanel.Controls.Add(this.readyChimeChangeButton);
        this.settingsPanel.Controls.Add(this.readyChimeTestButton);
        this.settingsPanel.Controls.Add(this.readyChimeClearButton);
        this.settingsPanel.Controls.Add(this.troubleChimeLabel);
        this.settingsPanel.Controls.Add(this.troubleChimePathBox);
        this.settingsPanel.Controls.Add(this.troubleChimeChangeButton);
        this.settingsPanel.Controls.Add(this.troubleChimeTestButton);
        this.settingsPanel.Controls.Add(this.troubleChimeClearButton);
        this.settingsPanel.Controls.Add(this.checkForUpdatesButton);
        this.settingsPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.settingsPanel.Location = new System.Drawing.Point(0, 0);
        this.settingsPanel.Name = "settingsPanel";
        this.settingsPanel.Size = new System.Drawing.Size(500, 260);
        this.settingsPanel.TabIndex = 2;
        // 
        // ftpPanel
        // 
        this.ftpPanel.Controls.Add(this.ftpBackButton);
        this.ftpPanel.Controls.Add(this.ftpHeaderLabel);
        this.ftpPanel.Controls.Add(this.ftpCreateDailyCheckBox);
        this.ftpPanel.Controls.Add(this.ftpEnsureTailCheckBox);
        this.ftpPanel.Controls.Add(this.ftpLocalPathLabel);
        this.ftpPanel.Controls.Add(this.ftpLocalPathBox);
        this.ftpPanel.Controls.Add(this.ftpLocalBrowseButton);
        this.ftpPanel.Controls.Add(this.ccsFtpLocalPathLabel);
        this.ftpPanel.Controls.Add(this.ccsFtpLocalPathBox);
        this.ftpPanel.Controls.Add(this.ccsFtpLocalBrowseButton);
        this.ftpPanel.Dock = System.Windows.Forms.DockStyle.Fill;
        this.ftpPanel.Location = new System.Drawing.Point(0, 0);
        this.ftpPanel.Name = "ftpPanel";
        this.ftpPanel.Size = new System.Drawing.Size(500, 260);
        this.ftpPanel.TabIndex = 5;
        //
        // ftpEnsureTailCheckBox
        // 
        this.ftpEnsureTailCheckBox.AutoSize = true;
        this.ftpEnsureTailCheckBox.Location = new System.Drawing.Point(24, 80);
        this.ftpEnsureTailCheckBox.Name = "ftpEnsureTailCheckBox";
        this.ftpEnsureTailCheckBox.Size = new System.Drawing.Size(263, 19);
        this.ftpEnsureTailCheckBox.TabIndex = 3;
        this.ftpEnsureTailCheckBox.Text = "Auto create/enter selected tail folder";
        this.ftpEnsureTailCheckBox.UseVisualStyleBackColor = true;
        this.ftpEnsureTailCheckBox.CheckedChanged += new System.EventHandler(this.FtpEnsureTailCheckBox_CheckedChanged);
        // 
        // ftpCreateDailyCheckBox
        // 
        this.ftpCreateDailyCheckBox.AutoSize = true;
        this.ftpCreateDailyCheckBox.Location = new System.Drawing.Point(24, 105);
        this.ftpCreateDailyCheckBox.Name = "ftpCreateDailyCheckBox";
        this.ftpCreateDailyCheckBox.Size = new System.Drawing.Size(178, 19);
        this.ftpCreateDailyCheckBox.TabIndex = 4;
        this.ftpCreateDailyCheckBox.Text = "Create new daily folders";
        this.ftpCreateDailyCheckBox.UseVisualStyleBackColor = true;
        this.ftpCreateDailyCheckBox.CheckedChanged += new System.EventHandler(this.FtpCreateDailyCheckBox_CheckedChanged);
        // 
        // settingsHeaderLabel
        // 
        this.settingsHeaderLabel.AutoSize = true;
        this.settingsHeaderLabel.Font = new System.Drawing.Font("Segoe UI", 11F, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Point);
        this.settingsHeaderLabel.Location = new System.Drawing.Point(20, 20);
        this.settingsHeaderLabel.Name = "settingsHeaderLabel";
        this.settingsHeaderLabel.Size = new System.Drawing.Size(0, 20);
        this.settingsHeaderLabel.TabIndex = 0;
        this.settingsHeaderLabel.Text = "";
        this.settingsHeaderLabel.Visible = false;
        // 
        // ftpHeaderLabel
        // 
        this.ftpHeaderLabel.AutoSize = true;
        this.ftpHeaderLabel.Font = new System.Drawing.Font("Segoe UI", 11F, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Point);
        this.ftpHeaderLabel.Location = new System.Drawing.Point(20, 20);
        this.ftpHeaderLabel.Name = "ftpHeaderLabel";
        this.ftpHeaderLabel.Size = new System.Drawing.Size(0, 20);
        this.ftpHeaderLabel.TabIndex = 24;
        this.ftpHeaderLabel.Text = "";
        this.ftpHeaderLabel.Visible = false;
        // 
        // trayToggleCheckBox
        // 
        this.trayToggleCheckBox.AutoSize = true;
        this.trayToggleCheckBox.Location = new System.Drawing.Point(24, 60);
        this.trayToggleCheckBox.Name = "trayToggleCheckBox";
        this.trayToggleCheckBox.Size = new System.Drawing.Size(210, 19);
        this.trayToggleCheckBox.TabIndex = 0;
        this.trayToggleCheckBox.Text = "Minimize to tray on close/minimize";
        this.trayToggleCheckBox.UseVisualStyleBackColor = true;
        this.trayToggleCheckBox.CheckedChanged += new System.EventHandler(this.TrayToggleCheckBox_CheckedChanged);
        //
        // startupUpdateCheckBox
        //
        this.startupUpdateCheckBox.AutoSize = true;
        this.startupUpdateCheckBox.Location = new System.Drawing.Point(24, 85);
        this.startupUpdateCheckBox.Name = "startupUpdateCheckBox";
        this.startupUpdateCheckBox.Size = new System.Drawing.Size(200, 19);
        this.startupUpdateCheckBox.TabIndex = 1;
        this.startupUpdateCheckBox.Text = "Check for updates on startup";
        this.startupUpdateCheckBox.UseVisualStyleBackColor = true;
        this.startupUpdateCheckBox.CheckedChanged += new System.EventHandler(this.StartupUpdateCheckBox_CheckedChanged);
        //
        // dailyUpdateCheckBox
        //
        this.dailyUpdateCheckBox.AutoSize = true;
        this.dailyUpdateCheckBox.Location = new System.Drawing.Point(24, 110);
        this.dailyUpdateCheckBox.Name = "dailyUpdateCheckBox";
        this.dailyUpdateCheckBox.Size = new System.Drawing.Size(160, 19);
        this.dailyUpdateCheckBox.TabIndex = 2;
        this.dailyUpdateCheckBox.Text = "Daily update check";
        this.dailyUpdateCheckBox.UseVisualStyleBackColor = true;
        this.dailyUpdateCheckBox.CheckedChanged += new System.EventHandler(this.DailyUpdateCheckBox_CheckedChanged);
        //
        // ftpLocalPathLabel
        // 
        this.ftpLocalPathLabel.AutoSize = true;
        this.ftpLocalPathLabel.Location = new System.Drawing.Point(24, 120);
        this.ftpLocalPathLabel.Name = "ftpLocalPathLabel";
        this.ftpLocalPathLabel.Size = new System.Drawing.Size(159, 15);
        this.ftpLocalPathLabel.TabIndex = 18;
        this.ftpLocalPathLabel.Text = "Default Log path:";
        //
        // ftpLocalPathBox
        //
        this.ftpLocalPathBox.Location = new System.Drawing.Point(24, 140);
        this.ftpLocalPathBox.Name = "ftpLocalPathBox";
        this.ftpLocalPathBox.Size = new System.Drawing.Size(356, 23);
        this.ftpLocalPathBox.TabIndex = 1;
        this.ftpLocalPathBox.Leave += new System.EventHandler(this.FtpLocalPathBox_Leave);
        //
        // ftpLocalBrowseButton
        //
        this.ftpLocalBrowseButton.Location = new System.Drawing.Point(386, 139);
        this.ftpLocalBrowseButton.Name = "ftpLocalBrowseButton";
        this.ftpLocalBrowseButton.Size = new System.Drawing.Size(100, 30);
        this.ftpLocalBrowseButton.TabIndex = 2;
        this.ftpLocalBrowseButton.Text = "Browse";
        this.ftpLocalBrowseButton.UseVisualStyleBackColor = true;
        this.ftpLocalBrowseButton.Click += new System.EventHandler(this.FtpLocalBrowseButton_Click);
        // 
        // ccsFtpLocalPathLabel
        // 
        this.ccsFtpLocalPathLabel.AutoSize = true;
        this.ccsFtpLocalPathLabel.Location = new System.Drawing.Point(24, 180);
        this.ccsFtpLocalPathLabel.Name = "ccsFtpLocalPathLabel";
        this.ccsFtpLocalPathLabel.Size = new System.Drawing.Size(189, 15);
        this.ccsFtpLocalPathLabel.TabIndex = 21;
        this.ccsFtpLocalPathLabel.Text = "CCS FTP local folder (optional):";
        //
        // ccsFtpLocalPathBox
        //
        this.ccsFtpLocalPathBox.Location = new System.Drawing.Point(24, 200);
        this.ccsFtpLocalPathBox.Name = "ccsFtpLocalPathBox";
        this.ccsFtpLocalPathBox.Size = new System.Drawing.Size(356, 23);
        this.ccsFtpLocalPathBox.TabIndex = 5;
        this.ccsFtpLocalPathBox.Leave += new System.EventHandler(this.CcsFtpLocalPathBox_Leave);
        //
        // ccsFtpLocalBrowseButton
        //
        this.ccsFtpLocalBrowseButton.Location = new System.Drawing.Point(386, 199);
        this.ccsFtpLocalBrowseButton.Name = "ccsFtpLocalBrowseButton";
        this.ccsFtpLocalBrowseButton.Size = new System.Drawing.Size(100, 30);
        this.ccsFtpLocalBrowseButton.TabIndex = 6;
        this.ccsFtpLocalBrowseButton.Text = "Browse";
        this.ccsFtpLocalBrowseButton.UseVisualStyleBackColor = true;
        this.ccsFtpLocalBrowseButton.Click += new System.EventHandler(this.CcsFtpLocalBrowseButton_Click);
        // 
        // csvPathLabel
        // 
        this.csvPathLabel.AutoSize = true;
        this.csvPathLabel.Location = new System.Drawing.Point(24, 140);
        this.csvPathLabel.Name = "csvPathLabel";
        this.csvPathLabel.Size = new System.Drawing.Size(64, 15);
        this.csvPathLabel.TabIndex = 17;
        this.csvPathLabel.Text = "CSV Path:";
        //
        // csvPathBox
        //
        this.csvPathBox.Location = new System.Drawing.Point(24, 160);
        this.csvPathBox.Name = "csvPathBox";
        this.csvPathBox.Size = new System.Drawing.Size(356, 23);
        this.csvPathBox.TabIndex = 3;
        this.csvPathBox.Leave += new System.EventHandler(this.CsvPathBox_Leave);
        //
        // csvBrowseButton
        //
        this.csvBrowseButton.Location = new System.Drawing.Point(386, 159);
        this.csvBrowseButton.Name = "csvBrowseButton";
        this.csvBrowseButton.Size = new System.Drawing.Size(100, 30);
        this.csvBrowseButton.TabIndex = 4;
        this.csvBrowseButton.Text = "Browse";
        this.csvBrowseButton.UseVisualStyleBackColor = true;
        this.csvBrowseButton.Click += new System.EventHandler(this.CsvBrowseButton_Click);
        //
        // ftpBackButton
        //
        this.ftpBackButton.Location = new System.Drawing.Point(386, 220);
        this.ftpBackButton.Name = "ftpBackButton";
        this.ftpBackButton.Size = new System.Drawing.Size(100, 30);
        this.ftpBackButton.TabIndex = 7;
        this.ftpBackButton.Text = "Back";
        this.ftpBackButton.UseVisualStyleBackColor = true;
        this.ftpBackButton.Click += new System.EventHandler(this.FtpBackButton_Click);
        // 
        // createDesktopShortcutButton
        // 
        this.createDesktopShortcutButton.Location = new System.Drawing.Point(24, 200);
        this.createDesktopShortcutButton.Name = "createDesktopShortcutButton";
        this.createDesktopShortcutButton.Size = new System.Drawing.Size(200, 30);
        this.createDesktopShortcutButton.TabIndex = 14;
        this.createDesktopShortcutButton.Text = "Create Desktop Shortcut";
        this.createDesktopShortcutButton.UseVisualStyleBackColor = true;
        this.createDesktopShortcutButton.Click += new System.EventHandler(this.CreateDesktopShortcutButton_Click);
        //
        // createStartMenuShortcutButton
        // 
        this.createStartMenuShortcutButton.Location = new System.Drawing.Point(24, 236);
        this.createStartMenuShortcutButton.Name = "createStartMenuShortcutButton";
        this.createStartMenuShortcutButton.Size = new System.Drawing.Size(200, 30);
        this.createStartMenuShortcutButton.TabIndex = 15;
        this.createStartMenuShortcutButton.Text = "Add Start Menu Shortcut";
        this.createStartMenuShortcutButton.UseVisualStyleBackColor = true;
        this.createStartMenuShortcutButton.Click += new System.EventHandler(this.CreateStartMenuShortcutButton_Click);
        //
        // settingsBackButton
        //
        this.settingsBackButton.Location = new System.Drawing.Point(354, 200);
        this.settingsBackButton.Name = "settingsBackButton";
        this.settingsBackButton.Size = new System.Drawing.Size(100, 30);
        this.settingsBackButton.TabIndex = 16;
        this.settingsBackButton.Text = "Back";
        this.settingsBackButton.UseVisualStyleBackColor = true;
        this.settingsBackButton.Click += new System.EventHandler(this.SettingsBackButton_Click);
        //
        // readyChimeLabel
        //
        this.readyChimeLabel.AutoSize = true;
        this.readyChimeLabel.Location = new System.Drawing.Point(24, 280);
        this.readyChimeLabel.Name = "readyChimeLabel";
        this.readyChimeLabel.Size = new System.Drawing.Size(80, 15);
        this.readyChimeLabel.TabIndex = 18;
        this.readyChimeLabel.Text = "Ready/Online Chime:";
        //
        // readyChimePathBox
        //
        this.readyChimePathBox.Location = new System.Drawing.Point(24, 300);
        this.readyChimePathBox.Name = "readyChimePathBox";
        this.readyChimePathBox.ReadOnly = true;
        this.readyChimePathBox.Size = new System.Drawing.Size(220, 23);
        this.readyChimePathBox.TabIndex = 5;
        //
        // readyChimeChangeButton
        //
        this.readyChimeChangeButton.Location = new System.Drawing.Point(250, 300);
        this.readyChimeChangeButton.Name = "readyChimeChangeButton";
        this.readyChimeChangeButton.Size = new System.Drawing.Size(80, 23);
        this.readyChimeChangeButton.TabIndex = 6;
        this.readyChimeChangeButton.Text = "Change...";
        this.readyChimeChangeButton.UseVisualStyleBackColor = true;
        this.readyChimeChangeButton.Click += new System.EventHandler(this.ReadyChimeChangeButton_Click);
        //
        // readyChimeTestButton
        //
        this.readyChimeTestButton.Location = new System.Drawing.Point(336, 300);
        this.readyChimeTestButton.Name = "readyChimeTestButton";
        this.readyChimeTestButton.Size = new System.Drawing.Size(60, 23);
        this.readyChimeTestButton.TabIndex = 7;
        this.readyChimeTestButton.Text = "Test";
        this.readyChimeTestButton.UseVisualStyleBackColor = true;
        this.readyChimeTestButton.Click += new System.EventHandler(this.ReadyChimeTestButton_Click);
        //
        // readyChimeClearButton
        //
        this.readyChimeClearButton.Location = new System.Drawing.Point(402, 300);
        this.readyChimeClearButton.Name = "readyChimeClearButton";
        this.readyChimeClearButton.Size = new System.Drawing.Size(60, 23);
        this.readyChimeClearButton.TabIndex = 8;
        this.readyChimeClearButton.Text = "Clear";
        this.readyChimeClearButton.UseVisualStyleBackColor = true;
        this.readyChimeClearButton.Click += new System.EventHandler(this.ReadyChimeClearButton_Click);
        //
        // troubleChimeLabel
        //
        this.troubleChimeLabel.AutoSize = true;
        this.troubleChimeLabel.Location = new System.Drawing.Point(24, 330);
        this.troubleChimeLabel.Name = "troubleChimeLabel";
        this.troubleChimeLabel.Size = new System.Drawing.Size(90, 15);
        this.troubleChimeLabel.TabIndex = 19;
        this.troubleChimeLabel.Text = "Disconnect Chime:";
        //
        // troubleChimePathBox
        //
        this.troubleChimePathBox.Location = new System.Drawing.Point(24, 350);
        this.troubleChimePathBox.Name = "troubleChimePathBox";
        this.troubleChimePathBox.ReadOnly = true;
        this.troubleChimePathBox.Size = new System.Drawing.Size(220, 23);
        this.troubleChimePathBox.TabIndex = 9;
        //
        // troubleChimeChangeButton
        //
        this.troubleChimeChangeButton.Location = new System.Drawing.Point(250, 350);
        this.troubleChimeChangeButton.Name = "troubleChimeChangeButton";
        this.troubleChimeChangeButton.Size = new System.Drawing.Size(80, 23);
        this.troubleChimeChangeButton.TabIndex = 10;
        this.troubleChimeChangeButton.Text = "Change...";
        this.troubleChimeChangeButton.UseVisualStyleBackColor = true;
        this.troubleChimeChangeButton.Click += new System.EventHandler(this.TroubleChimeChangeButton_Click);
        //
        // troubleChimeTestButton
        //
        this.troubleChimeTestButton.Location = new System.Drawing.Point(336, 350);
        this.troubleChimeTestButton.Name = "troubleChimeTestButton";
        this.troubleChimeTestButton.Size = new System.Drawing.Size(60, 23);
        this.troubleChimeTestButton.TabIndex = 11;
        this.troubleChimeTestButton.Text = "Test";
        this.troubleChimeTestButton.UseVisualStyleBackColor = true;
        this.troubleChimeTestButton.Click += new System.EventHandler(this.TroubleChimeTestButton_Click);
        //
        // troubleChimeClearButton
        //
        this.troubleChimeClearButton.Location = new System.Drawing.Point(402, 350);
        this.troubleChimeClearButton.Name = "troubleChimeClearButton";
        this.troubleChimeClearButton.Size = new System.Drawing.Size(60, 23);
        this.troubleChimeClearButton.TabIndex = 12;
        this.troubleChimeClearButton.Text = "Clear";
        this.troubleChimeClearButton.UseVisualStyleBackColor = true;
        this.troubleChimeClearButton.Click += new System.EventHandler(this.TroubleChimeClearButton_Click);
        //
        // checkForUpdatesButton
        //
        this.checkForUpdatesButton.Location = new System.Drawing.Point(336, 230);
        this.checkForUpdatesButton.Name = "checkForUpdatesButton";
        this.checkForUpdatesButton.Size = new System.Drawing.Size(150, 30);
        this.checkForUpdatesButton.TabIndex = 13;
        this.checkForUpdatesButton.Text = "Check for Updates";
        this.checkForUpdatesButton.UseVisualStyleBackColor = true;
        this.checkForUpdatesButton.Click += new System.EventHandler(this.CheckForUpdatesButton_Click);
        //
        // rdpSmartSizingCheckBox
        // 
        this.rdpSmartSizingCheckBox.AutoSize = true;
        this.rdpSmartSizingCheckBox.Location = new System.Drawing.Point(24, 52);
        this.rdpSmartSizingCheckBox.Name = "rdpSmartSizingCheckBox";
        this.rdpSmartSizingCheckBox.Size = new System.Drawing.Size(176, 19);
        this.rdpSmartSizingCheckBox.TabIndex = 0;
        this.rdpSmartSizingCheckBox.Text = "Scale to fit (smart sizing)";
        this.rdpSmartSizingCheckBox.UseVisualStyleBackColor = true;
        this.rdpSmartSizingCheckBox.CheckedChanged += new System.EventHandler(this.RdpSmartSizingCheckBox_CheckedChanged);
        // 
        // rdpResolutionLabel
        // 
        this.rdpResolutionLabel.AutoSize = true;
        this.rdpResolutionLabel.Location = new System.Drawing.Point(24, 83);
        this.rdpResolutionLabel.Name = "rdpResolutionLabel";
        this.rdpResolutionLabel.Size = new System.Drawing.Size(123, 15);
        this.rdpResolutionLabel.TabIndex = 2;
        this.rdpResolutionLabel.Text = "Resolution (window):";
        //
        // rdpResolutionComboBox
        //
        this.rdpResolutionComboBox.DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList;
        this.rdpResolutionComboBox.FormattingEnabled = true;
        this.rdpResolutionComboBox.Location = new System.Drawing.Point(24, 101);
        this.rdpResolutionComboBox.Name = "rdpResolutionComboBox";
        this.rdpResolutionComboBox.Size = new System.Drawing.Size(320, 23);
        this.rdpResolutionComboBox.TabIndex = 1;
        this.rdpResolutionComboBox.SelectedIndexChanged += new System.EventHandler(this.RdpResolutionComboBox_SelectedIndexChanged);
        // 
        // rdpClipboardCheckBox
        // 
        this.rdpClipboardCheckBox.AutoSize = true;
        this.rdpClipboardCheckBox.Location = new System.Drawing.Point(24, 132);
        this.rdpClipboardCheckBox.Name = "rdpClipboardCheckBox";
        this.rdpClipboardCheckBox.Size = new System.Drawing.Size(153, 19);
        this.rdpClipboardCheckBox.TabIndex = 2;
        this.rdpClipboardCheckBox.Text = "Enable clipboard sync";
        this.rdpClipboardCheckBox.UseVisualStyleBackColor = true;
        this.rdpClipboardCheckBox.CheckedChanged += new System.EventHandler(this.RdpClipboardCheckBox_CheckedChanged);
        // 
        // rdpReconnectCheckBox
        // 
        this.rdpReconnectCheckBox.AutoSize = true;
        this.rdpReconnectCheckBox.Location = new System.Drawing.Point(24, 157);
        this.rdpReconnectCheckBox.Name = "rdpReconnectCheckBox";
        this.rdpReconnectCheckBox.Size = new System.Drawing.Size(170, 19);
        this.rdpReconnectCheckBox.TabIndex = 3;
        this.rdpReconnectCheckBox.Text = "Reconnect if disconnected";
        this.rdpReconnectCheckBox.UseVisualStyleBackColor = true;
        this.rdpReconnectCheckBox.CheckedChanged += new System.EventHandler(this.RdpReconnectCheckBox_CheckedChanged);
        // 
        // rdpMapDrivesCheckBox
        // 
        this.rdpMapDrivesCheckBox.AutoSize = true;
        this.rdpMapDrivesCheckBox.Location = new System.Drawing.Point(24, 188);
        this.rdpMapDrivesCheckBox.Name = "rdpMapDrivesCheckBox";
        this.rdpMapDrivesCheckBox.Size = new System.Drawing.Size(191, 19);
        this.rdpMapDrivesCheckBox.TabIndex = 4;
        this.rdpMapDrivesCheckBox.Text = "Map all local drives";
        this.rdpMapDrivesCheckBox.UseVisualStyleBackColor = true;
        this.rdpMapDrivesCheckBox.CheckedChanged += new System.EventHandler(this.RdpMapDrivesCheckBox_CheckedChanged);
        // 
        // rdpMapFoldersLabel
        // 
        this.rdpMapFoldersLabel.AutoSize = true;
        this.rdpMapFoldersLabel.Location = new System.Drawing.Point(24, 111);
        this.rdpMapFoldersLabel.Name = "rdpMapFoldersLabel";
        this.rdpMapFoldersLabel.Size = new System.Drawing.Size(135, 15);
        this.rdpMapFoldersLabel.TabIndex = 7;
        this.rdpMapFoldersLabel.Text = "Custom mapped folders:";
        // 
        // rdpMapFoldersListBox
        // 
        this.rdpMapFoldersListBox.FormattingEnabled = true;
        this.rdpMapFoldersListBox.ItemHeight = 15;
        this.rdpMapFoldersListBox.Location = new System.Drawing.Point(24, 131);
        this.rdpMapFoldersListBox.Name = "rdpMapFoldersListBox";
        this.rdpMapFoldersListBox.Size = new System.Drawing.Size(320, 70);
        this.rdpMapFoldersListBox.TabIndex = 5;
        //
        // rdpAddFolderButton
        //
        this.rdpAddFolderButton.Location = new System.Drawing.Point(354, 131);
        this.rdpAddFolderButton.Name = "rdpAddFolderButton";
        this.rdpAddFolderButton.Size = new System.Drawing.Size(100, 30);
        this.rdpAddFolderButton.TabIndex = 6;
        this.rdpAddFolderButton.Text = "Add Folder";
        this.rdpAddFolderButton.UseVisualStyleBackColor = true;
        this.rdpAddFolderButton.Click += new System.EventHandler(this.RdpAddFolderButton_Click);
        //
        // rdpRemoveFolderButton
        //
        this.rdpRemoveFolderButton.Location = new System.Drawing.Point(354, 167);
        this.rdpRemoveFolderButton.Name = "rdpRemoveFolderButton";
        this.rdpRemoveFolderButton.Size = new System.Drawing.Size(100, 30);
        this.rdpRemoveFolderButton.TabIndex = 7;
        this.rdpRemoveFolderButton.Text = "Remove";
        this.rdpRemoveFolderButton.UseVisualStyleBackColor = true;
        this.rdpRemoveFolderButton.Click += new System.EventHandler(this.RdpRemoveFolderButton_Click);
        // 
        // rdpHeaderLabel
        // 
        this.rdpHeaderLabel.AutoSize = true;
        this.rdpHeaderLabel.Font = new System.Drawing.Font("Segoe UI", 11F, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Point);
        this.rdpHeaderLabel.Location = new System.Drawing.Point(20, 20);
        this.rdpHeaderLabel.Name = "rdpHeaderLabel";
        this.rdpHeaderLabel.Size = new System.Drawing.Size(0, 20);
        this.rdpHeaderLabel.TabIndex = 0;
        this.rdpHeaderLabel.Text = "";
        this.rdpHeaderLabel.Visible = false;
        //
        // rdpBackButton
        //
        this.rdpBackButton.Location = new System.Drawing.Point(354, 215);
        this.rdpBackButton.Name = "rdpBackButton";
        this.rdpBackButton.Size = new System.Drawing.Size(100, 30);
        this.rdpBackButton.TabIndex = 8;
        this.rdpBackButton.Text = "Back";
        this.rdpBackButton.UseVisualStyleBackColor = true;
        this.rdpBackButton.Click += new System.EventHandler(this.SettingsBackButton_Click);
        // 
        // pingTimer
        // 
        this.pingTimer.Interval = 1000;
        // pingTimer.Tick handler removed — PingModule owns the ping loop
        // 
        // animationTimer
        // 
        this.animationTimer.Interval = 300;
        this.animationTimer.Tick += new System.EventHandler(this.AnimationTimer_Tick);
        //
        // readyMonitorTimer
        // 
        this.readyMonitorTimer.Interval = 5000;
        // readyMonitorTimer.Tick handler removed — PingModule owns the ready monitor
        // 
        // Form1
        // 
        this.AutoScaleDimensions = new System.Drawing.SizeF(96F, 96F);
        this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi;
        this.ClientSize = new System.Drawing.Size(529, 324);
        this.Controls.Add(this.rdpPanel);
        this.Controls.Add(this.ftpPanel);
        this.Controls.Add(this.settingsPanel);
        this.Controls.Add(this.credentialPanel);
        this.Controls.Add(this.mainPanel);
        this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
        this.MaximizeBox = false;
        this.MinimizeBox = false;
        this.Name = "Form1";
        this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
        this.Text = "The Connector";
        this.FormClosing += new System.Windows.Forms.FormClosingEventHandler(this.Form1_FormClosing);
        this.Shown += new System.EventHandler(this.Form1_Shown);
        this.mainPanel.ResumeLayout(false);
        this.mainPanel.PerformLayout();
        this.credentialPanel.ResumeLayout(false);
        this.credentialPanel.PerformLayout();
        this.rdpPanel.ResumeLayout(false);
        this.rdpPanel.PerformLayout();
        this.settingsPanel.ResumeLayout(false);
        this.settingsPanel.PerformLayout();
        this.ftpPanel.ResumeLayout(false);
        this.ftpPanel.PerformLayout();
        this.ResumeLayout(false);

    }

    #endregion

    private Label searchLabel;
    private TextBox searchBox;
    private Button searchClearButton;
    private Label tailLabel;
    private ComboBox tailDropdown;
    private Button tailRefreshButton;
    private TextBox tailEditBox;
    private TextBox serialEditBox;
    private Label snPrefixLabel;
    private Label ipLabel;
    private TextBox ipBox;
    private Button actionButton;
    private Button ftpButton;
    private Button vncButton;
    private CheckBox ftpEnsureTailCheckBox;
    private CheckBox ftpCreateDailyCheckBox;
    private Button sfcsButton;
    private Button shellButton;
    private Button routerButton;
    private Button dplButton;
    private Button evmxButton;
    private Button mxoButton;
    private Button pclButton;
    private Button assetPandaButton;
    private Button meridianButton;
    private Button flightAwareButton;
    private Button logsButton;
    private Panel quickbaseStatusDot;
    private Panel assetStatusDot;
    private Button ccsFtpButton;
    private Button ccsShellButton;
    private Button ccsRebootButton;
    private Button sfcsRebootButton;
    private Button shutdownButton;
    private Button rebootButton;
    private Label pingTimeLabel;
    private Label usernameLabel;
    private TextBox usernameBox;
    private Label passwordLabel;
    private TextBox passwordBox;
    private Label ccsUsernameLabel;
    private TextBox ccsUsernameBox;
    private Label ccsPasswordLabel;
    private TextBox ccsPasswordBox;
    private Label statusLabel;
    private Button credentialsButton;
    private Button credentialSaveButton;
    private TextBox rdpPasswordBox;
    private Label rdpPasswordLabel;
    private TextBox rdpUsernameBox;
    private Label rdpUsernameLabel;
    private Panel mainPanel;
    private Panel credentialPanel;
    private Panel settingsPanel;
    private Panel rdpPanel;
    private Label rdpHeaderLabel;
    private Button rdpBackButton;
    private System.Windows.Forms.Timer pingTimer;
    private System.Windows.Forms.Timer animationTimer;
    private System.Windows.Forms.Timer readyMonitorTimer;
    private Label settingsHeaderLabel;
    private Button settingsBackButton;
    private Label readyChimeLabel;
    private TextBox readyChimePathBox;
    private Button readyChimeChangeButton;
    private Button readyChimeTestButton;
    private Button readyChimeClearButton;
    private Label troubleChimeLabel;
    private TextBox troubleChimePathBox;
    private Button troubleChimeChangeButton;
    private Button troubleChimeTestButton;
    private Button troubleChimeClearButton;
    private CheckBox rdpMapDrivesCheckBox;
    private Label rdpMapFoldersLabel;
    private ListBox rdpMapFoldersListBox;
    private Button rdpAddFolderButton;
    private Button rdpRemoveFolderButton;
    private CheckBox rdpSmartSizingCheckBox;
    private Label rdpResolutionLabel;
    private ComboBox rdpResolutionComboBox;
    private CheckBox rdpClipboardCheckBox;
    private CheckBox rdpReconnectCheckBox;
    private CheckBox trayToggleCheckBox;
    private CheckBox startupUpdateCheckBox;
    private CheckBox dailyUpdateCheckBox;
    private Panel ftpPanel;
    private Label ftpHeaderLabel;
    private Button ftpBackButton;
    private Label ftpLocalPathLabel;
    private TextBox ftpLocalPathBox;
    private Button ftpLocalBrowseButton;
    private Label ccsFtpLocalPathLabel;
    private TextBox ccsFtpLocalPathBox;
    private Button ccsFtpLocalBrowseButton;
    private Label csvPathLabel;
    private TextBox csvPathBox;
    private Button csvBrowseButton;
    private Button checkForUpdatesButton;
    private Button createDesktopShortcutButton;
    private Button createStartMenuShortcutButton;
}
