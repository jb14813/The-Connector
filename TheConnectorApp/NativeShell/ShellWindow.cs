namespace TheConnectorApp.NativeShell;

/// <summary>A captured context's presentation; switching the main app tab never retargets it.</summary>
internal sealed class ShellWindow : Form
{
    internal ShellWindowGroup Group { get; }
    internal TabControl TabHost => _tabs;
    internal TabStripControl TabStrip => _tabStrip;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Form owns this child control tree. Base Form.Dispose must unwind focus/HWND ownership before destroying the native terminal parent; early TabControl.Dispose causes a native focus callback after terminal destruction.")]
    private readonly ShellTabHost _tabs = new() { Dock = DockStyle.Fill };
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Form owns and disposes this child control through Controls; retain normal parent-owned teardown.")]
    private readonly TabStripControl _tabStrip = new()
    {
        Dock = DockStyle.Top,
        Height = 28,
        AllowCloseLastTab = true,
        AlwaysShowPlus = true,
        AllowHorizontalScroll = true,
        AllowTabDrag = true
    };
    private readonly ShellTabDragController _dragController;
    internal ShellTabDragController DragController => _dragController;
    private readonly ToolStripStatusLabel _status = new();
    private bool _disposed;
    private bool _stripDirty = true;

    public ShellWindow(ConnectionContext context) : this(new ShellWindowGroup(context))
    {
        AddSessionTab();
    }

    // Empty peer: transferring into this host never opens another SSH session.
    internal ShellWindow(ShellWindowGroup group)
    {
        Group = group;
        var context = group.Context;
        Text = $"Shell — {context.Tail} ({context.TargetIp})";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(900, 560);
        MinimumSize = new Size(480, 300);
        Font = SystemFonts.MessageBoxFont;
        var status = new StatusStrip();
        status.Items.Add(_status);
        Controls.Add(_tabs);
        Controls.Add(_tabStrip);
        Controls.Add(status);
        _tabStrip.PlusClicked += AddSessionTab;
        _tabStrip.TabCloseClicked += CloseTab;
        _tabStrip.TabClicked += index =>
        {
            if (index >= 0 && index < _tabs.TabCount) _tabs.SelectedIndex = index;
            FocusSelectedTerminal();
        };
        _tabs.SelectedIndexChanged += (_, _) => { _stripDirty = true; UpdateStatus(); FocusSelectedTerminal(); };
        Activated += (_, _) => Group.Activate(this);
        group.Register(this);
        _dragController = new ShellTabDragController(this);
        UpdateStatus();
    }

    public void Present()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (!Visible) Show();
        Activate();
        Group.Activate(this);
        FocusSelectedTerminal();
    }

    internal void AddSessionTab()
    {
        if (_disposed || !Group.CanOpen) return;
        var tab = new ShellSessionTab(this, Group.NextLabel());
        var page = tab.Page;
        _stripDirty = true;
        _tabs.TabPages.Add(page);
        _tabs.SelectedTab = page;
        Group.RefreshWindows();
    }

    private void CloseTab(int index)
    {
        if (index < 0 || index >= _tabs.TabCount) return;
        var page = _tabs.TabPages[index];
        var selectedPage = _tabs.SelectedTab;
        bool wasSelected = selectedPage == page;
        ((ShellSessionTab)page.Tag!).Session?.Close();
        _stripDirty = true;
        _tabs.TabPages.Remove(page);
        // Before HWND creation TabControl retains its numeric selection. Preserve
        // the same page identity when removing an earlier renderer-pending tab.
        if (!wasSelected && selectedPage is not null) _tabs.SelectedTab = selectedPage;
        page.Dispose();
        Group.RefreshWindows();
        if (wasSelected) FocusSelectedTerminal();
    }

    internal void FocusSelectedTerminal()
    {
        if (_tabs.SelectedTab?.Tag is ShellSessionTab tab) tab.View.FocusTerminal();
    }

    internal void TabsChanged()
    {
        _stripDirty = true;
        UpdateStatus();
    }

    internal void UpdateStatus()
    {
        if (_disposed) return;
        foreach (TabPage page in _tabs.TabPages)
        {
            var tab = (ShellSessionTab)page.Tag!;
            if (tab.Session?.State == ShellSessionState.Ended && !tab.MarkedEnded)
            {
                tab.MarkedEnded = true;
                page.Text += " — ended";
                _stripDirty = true;
            }
        }
        _tabStrip.PlusEnabled = Group.CanOpen;
        if (_stripDirty)
        {
            _tabStrip.SetTabs(_tabs.TabPages.Cast<TabPage>()
                .Select(page => new TabInfo { Label = page.Text, IsActive = page == _tabs.SelectedTab }).ToList());
            _stripDirty = false;
        }
        _status.Text = _tabs.SelectedTab?.Tag is ShellSessionTab selected
            ? selected.Session?.State switch
            {
                ShellSessionState.Open => "Connected",
                ShellSessionState.Ended => selected.Session.Ended.IsCompletedSuccessfully
                    ? $"Ended — {selected.Session.Ended.Result} Read-only; select text to copy."
                    : "Ended — read-only; select text to copy.",
                _ => selected.Reason ?? "Opening shell…"
            }
            : Group.Context.ShellSessions.IsAvailable ? "Use + to open a shell." : "SSH not connected.";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (Group.DeferClose(this)) e.Cancel = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed && Group.DeferClose(this)) return;
        if (disposing && !_disposed)
        {
            _disposed = true;
            _dragController.Dispose();
            foreach (TabPage page in _tabs.TabPages)
            {
                // Close starts owned-channel cleanup off-thread; never join it on the UI.
                ((ShellSessionTab)page.Tag!).Session?.Close();
            }
            _status.Dispose();
            Group.Unregister(this);
        }
        base.Dispose(disposing);
    }

    // Keep TabControl's selection/visibility and Form-owned HWND lifetime, but let
    // each page cover the stock header area. Only the shared strip presents tabs.
    private sealed class ShellTabHost : TabControl
    {
        // Multiline prevents the stock native up/down window from painting over
        // the selected page when many retained ended tabs exceed the host width.
        public ShellTabHost() => Multiline = true;
        public override Rectangle DisplayRectangle => ClientRectangle;
    }

}
