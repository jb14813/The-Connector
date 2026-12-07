namespace TheConnectorApp.Services;

/// <summary>
/// Owns the system-tray NotifyIcon lifecycle: create, show, hide, restore,
/// and the inter-process "show" event that activates the window when a
/// second instance is launched.
/// </summary>
internal sealed class TrayManager : IDisposable
{
    private readonly Form _owner;
    private NotifyIcon? _trayIcon;
    private ContextMenuStrip? _trayMenu;
    private RegisteredWaitHandle? _showWaitHandle;
    private volatile bool _disposed;

    public TrayManager(Form owner)
    {
        _owner = owner;
    }

    /// <summary>
    /// Raised when the user clicks "Exit" in the tray context menu.
    /// Form1 handles this to perform save/cleanup/Application.Exit().
    /// </summary>
    public event Action? ExitRequested;

    /// <summary>
    /// Creates the NotifyIcon with a caller-owned icon, tooltip text, and context menu.
    /// </summary>
    public void Initialize(string title, Icon? icon) => Initialize(title, icon, visible: true);

    internal void Initialize(string title, Icon? icon, bool visible)
    {
        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.Add("Open", null, (_, _) => RestoreFromTray());
        _trayMenu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());

        _trayIcon = new NotifyIcon
        {
            Icon = icon,
            Visible = visible,
            Text = title,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    /// <summary>
    /// Hides the owner form into the system tray.
    /// </summary>
    public void HideToTray()
    {
        _owner.ShowInTaskbar = false;
        _owner.Hide();
    }

    /// <summary>
    /// Restores the owner form from the system tray, bringing it to the foreground.
    /// </summary>
    public void RestoreFromTray()
    {
        bool wasHidden = !_owner.Visible || !_owner.ShowInTaskbar || _owner.WindowState == FormWindowState.Minimized;
        if (wasHidden)
        {
            _owner.ShowInTaskbar = true;
            _owner.Show();
            _owner.WindowState = FormWindowState.Normal;
        }
        _owner.Activate();
        _owner.BringToFront();
    }

    /// <summary>
    /// Registers a ThreadPool wait on <see cref="Program.ShowEvent"/> so that
    /// signaling the named event from a second process instance brings the
    /// existing window to the foreground.
    /// </summary>
    public void RegisterShowEvent()
    {
        if (Program.ShowEvent is null)
        {
            return;
        }

        _showWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            Program.ShowEvent,
            (_, _) =>
            {
                try
                {
                    if (_disposed) return;
                    // Check IsHandleCreated BEFORE BeginInvoke — calling
                    // BeginInvoke on a form with no handle throws
                    // InvalidOperationException. During startup, the handle
                    // may not exist yet when a second instance signals.
                    if (!_owner.IsHandleCreated) return;
                    _owner.BeginInvoke((Action)(() =>
                    {
                        try
                        {
                            if (_disposed) return;
                            RestoreFromTray();
                        }
                        catch
                        {
                            // ignore show failures
                        }
                    }));
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            },
            null,
            -1,
            executeOnlyOnce: false);
    }

    public bool IsHidden => !_owner.Visible || !_owner.ShowInTaskbar;

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        _trayIcon?.ShowBalloonTip(3000, title, text, icon);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _showWaitHandle?.Unregister(null);
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _trayMenu?.Dispose();
    }
}
