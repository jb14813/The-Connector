using Microsoft.Terminal.Wpf;
using System.Windows.Forms.Integration;

namespace TheConnectorApp.NativeShell;

/// <summary>
/// Per-view renderer only. The owning session supplies ordered UI-thread output
/// and subscribes to input with a nonblocking transport queue. No SSH is owned here.
/// </summary>
internal sealed class NativeTerminalView : UserControl
{
    private readonly ElementHost host;
    private readonly TerminalControl terminal;
    private readonly RendererConnection bridge;
    private readonly int uiThreadId = Environment.CurrentManagedThreadId;
    private bool disposed;

    public bool IsReady { get; private set; }
    public event EventHandler? Ready;
    public event Action<string>? InputReceived;
    /// <summary>Columns first, rows second; never reports zero dimensions.</summary>
    public event Action<int, int>? TerminalResized;

    public NativeTerminalView()
    {
        terminal = new TerminalControl();
        bridge = new RendererConnection(this);
        host = new ElementHost { Dock = DockStyle.Fill, Child = terminal };
        Controls.Add(host);
        terminal.Loaded += TerminalLoaded;
    }

    public void AppendOutput(string text)
    {
        VerifyUiThread();
        if (disposed) return;
        if (!IsReady) throw new InvalidOperationException("Wait for Ready before delivering terminal output.");
        if (!string.IsNullOrEmpty(text)) bridge.Output(text);
    }

    public void FocusTerminal()
    {
        VerifyUiThread();
        if (IsReady && !disposed && Visible) terminal.Focus();
    }

    private void TerminalLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (disposed || IsReady) return;
        // Loaded follows HwndHost construction. Never reattach on hide/show:
        // assigning Connection resets the upstream display.
        terminal.Connection = bridge;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!disposed && IsReady && Visible)
        {
            // Hidden layout can resize the native viewport while bridge callbacks
            // are suppressed. Replay its current positive size after show/layout,
            // without reattaching the connection or clearing retained output.
            PostCallback(() => bridge.Resize((uint)terminal.Rows, (uint)terminal.Columns));
        }
    }

    private void VerifyUiThread()
    {
        if (Environment.CurrentManagedThreadId != uiThreadId)
            throw new InvalidOperationException("Native terminal access requires its owning UI thread.");
    }

    private void PostCallback(Action callback)
    {
        if (disposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke((Action)(() =>
            {
                if (!disposed) callback();
            }));
        }
        catch (InvalidOperationException) when (disposed || !IsHandleCreated) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            VerifyUiThread();
            disposed = true;
            IsReady = false;
            Ready = null;
            InputReceived = null;
            TerminalResized = null;
            terminal.Loaded -= TerminalLoaded;
            // Keep this inert bridge attached while disconnected; detach only here.
            bridge.Close();
            terminal.Dispose();
            host.Child = null;
            host.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class RendererConnection(NativeTerminalView owner) : ITerminalConnection
    {
        private bool closed;
        public event EventHandler<TerminalOutputEventArgs>? TerminalOutput;
        public void Start()
        {
            if (closed || owner.IsReady) return;
            owner.IsReady = true;
            owner.PostCallback(() =>
            {
                owner.Ready?.Invoke(owner, EventArgs.Empty);
                Resize((uint)owner.terminal.Rows, (uint)owner.terminal.Columns);
            });
        }
        public void WriteInput(string data)
        {
            if (!closed) owner.PostCallback(() => owner.InputReceived?.Invoke(data));
        }
        public void Resize(uint rows, uint columns)
        {
            if (!closed && owner.Visible && rows > 0 && columns > 0)
                owner.PostCallback(() => owner.TerminalResized?.Invoke(checked((int)columns), checked((int)rows)));
        }
        public void Close() { closed = true; TerminalOutput = null; }
        internal void Output(string text)
        {
            if (!closed) TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(text));
        }
    }
}
