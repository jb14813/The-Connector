namespace TheConnectorApp.NativeShell;

/// <summary>The intact presentation unit; callbacks follow its current host.</summary>
internal sealed class ShellSessionTab
{
    public TabPage Page { get; }
    public NativeTerminalView View { get; }
    public ShellWindow Host { get; set; }
    public ShellSession? Session;
    public int Columns = 80;
    public int Rows = 24;
    public bool Attached;
    public bool AttachmentCompleted { get; private set; }
    public bool MarkedEnded;
    public string? Reason;

    public ShellSessionTab(ShellWindow host, string label)
    {
        Host = host;
        View = new NativeTerminalView { Dock = DockStyle.Fill };
        Page = new TabPage(label) { Tag = this };
        Page.Controls.Add(View);
        View.Ready += OnReady;
        View.InputReceived += text => Session?.TryQueueInput(text);
        View.TerminalResized += (columns, rows) =>
        {
            Columns = columns;
            Rows = rows;
            Session?.Resize(columns, rows);
        };
    }

    private void OnReady(object? sender, EventArgs e)
    {
        if (Host.IsDisposed || Page.IsDisposed || Attached) return;
        // Synchronous UI transition: pending becomes an actual owner reservation.
        Attached = true;
        if (Host.Group.Context.ShellSessions.TryOpen(Columns, Rows, out var session)) Session = session;
        else Reason = "SSH not connected or three sessions still closing.";
        Host.Group.RefreshWindows();
        if (Host.TabHost.SelectedTab == Page) View.FocusTerminal();
        // IsReady alone precedes this callback. A transfer must wait until all
        // attachment/focus processing from the explicit open has completed.
        AttachmentCompleted = true;
    }
}
