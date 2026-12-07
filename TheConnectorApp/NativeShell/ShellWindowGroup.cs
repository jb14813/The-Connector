namespace TheConnectorApp.NativeShell;

/// <summary>UI-only ownership for one context; channel lifetime stays in ShellSessions.</summary>
internal sealed class ShellWindowGroup : IDisposable
{
    private readonly List<ShellWindow> _windows = [];
    private readonly HashSet<ShellWindow> _deferredClosures = [];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30 };
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Borrowed MRU alias into _windows; Dispose tears down every owned peer through that collection.")]
    private ShellWindow? _mostRecent;
    private int _nextNumber;
    private int _drainIndex;
    private bool _disposed;
    private bool _moving;
    private volatile bool _disposeRequested;

    internal ConnectionContext Context { get; }
    public event Action? Closed;
    internal bool CanOpen => !_disposed && !_disposeRequested && Context.ShellSessions.IsAvailable &&
        Context.ShellSessions.ReservedCount + Tabs().Count(tab => !tab.Attached) < 3;

    public ShellWindowGroup(ConnectionContext context)
    {
        Context = context;
        Context.ShellPresentationInvalidated += ClosePresentation;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    public ShellWindow Present()
    {
        ObjectDisposedException.ThrowIf(_disposed || _disposeRequested, this);
        var window = _mostRecent ?? _windows.LastOrDefault(window => !window.IsDisposed);
        if (window is null)
        {
            window = new ShellWindow(this);
            window.AddSessionTab();
        }
        window.Present();
        return window;
    }

    internal void Register(ShellWindow window)
    {
        ObjectDisposedException.ThrowIf(_disposed || _disposeRequested, this);
        _windows.Add(window);
    }

    internal void Activate(ShellWindow window)
    {
        if (_disposed || _moving || !_windows.Contains(window) || window.IsDisposed) return;
        _mostRecent = window;
        _windows.Remove(window);
        _windows.Add(window);
    }

    internal void Unregister(ShellWindow window)
    {
        _windows.Remove(window);
        if (ReferenceEquals(_mostRecent, window)) _mostRecent = _windows.LastOrDefault();
        if (_windows.Count == 0) Dispose();
        else RefreshWindows();
    }

    internal string NextLabel() => $"Shell {++_nextNumber}";

    internal void RefreshWindows()
    {
        foreach (var window in _windows.ToArray()) window.UpdateStatus();
    }

    private IEnumerable<ShellSessionTab> Tabs() => _windows
        .Where(window => !window.IsDisposed)
        .SelectMany(window => window.TabHost.TabPages.Cast<TabPage>())
        .Select(page => (ShellSessionTab)page.Tag!);

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _moving) return;
        if (_disposeRequested) { Dispose(); return; }
        DrainOutput();
        RefreshWindows();
    }

    private void DrainOutput()
    {
        // One context budget, including hidden/minimized views in every peer.
        var tabs = Tabs().ToArray();
        int remaining = 32 * 1024;
        int idle = 0;
        while (tabs.Length > 0 && remaining > 0 && idle < tabs.Length)
        {
            _drainIndex %= tabs.Length;
            var tab = tabs[_drainIndex++];
            var output = tab.View.IsReady ? tab.Session?.DrainOutput(Math.Min(4096, remaining)) : null;
            if (string.IsNullOrEmpty(output)) { idle++; continue; }
            idle = 0;
            remaining -= output.Length;
            tab.View.AppendOutput(output);
        }
    }

    public bool TryMoveTab(ShellWindow source, int sourceIndex, ShellWindow destination, int destinationIndex)
    {
        if (!CanMove(source, sourceIndex, destination, destinationIndex)) return false;
        // Prepare a real destination HWND before detaching the native page. No
        // Show/Activate here: rejected preparation must not steal focus or MRU.
        _ = destination.Handle;
        _ = destination.TabHost.Handle;
        if (!CanMove(source, sourceIndex, destination, destinationIndex)) return false;
        var page = source.TabHost.TabPages[sourceIndex];
        var tab = (ShellSessionTab)page.Tag!;
        var sourceSelection = source.TabHost.SelectedTab;
        var destinationSelection = destination.TabHost.SelectedTab;
        bool sameHost = ReferenceEquals(source, destination);
        int finalIndex = destinationIndex;
        if (sameHost && finalIndex > sourceIndex) finalIndex--;
        bool succeeded = false;
        _moving = true;
        try
        {
            if (!sameHost) destination.TabHost.TabPages.Add(page);
            if (destination.TabHost.TabPages.IndexOf(page) != finalIndex)
            {
                destination.TabHost.TabPages.Remove(page);
                destination.TabHost.TabPages.Insert(finalIndex, page);
            }
            tab.Host = destination;
            destination.TabHost.SelectedTab = page;
            if (!sameHost && sourceSelection != page && sourceSelection is not null)
                source.TabHost.SelectedTab = sourceSelection;
            succeeded = !_disposeRequested && _deferredClosures.Count == 0;
        }
        catch (InvalidOperationException) { }
        catch (ArgumentException) { }
        finally
        {
            if (!succeeded && !page.IsDisposed)
            {
                // Recover the original intact unit and both original selections.
                if (page.Parent != source.TabHost) source.TabHost.TabPages.Add(page);
                if (source.TabHost.TabPages.IndexOf(page) != sourceIndex)
                {
                    source.TabHost.TabPages.Remove(page);
                    source.TabHost.TabPages.Insert(sourceIndex, page);
                }
                tab.Host = source;
                source.TabHost.SelectedTab = sourceSelection;
                if (!sameHost) destination.TabHost.SelectedTab = destinationSelection;
            }
            _moving = false;
            source.TabsChanged();
            destination.TabsChanged();
            if (_disposeRequested) Dispose();
            else
            {
                foreach (var window in _deferredClosures.ToArray()) window.Dispose();
                _deferredClosures.Clear();
            }
        }
        if (!succeeded || _disposed || destination.IsDisposed) return false;
        Activate(destination);
        if (!sameHost && source.TabHost.TabCount == 0) source.Close();
        RefreshWindows();
        destination.FocusSelectedTerminal();
        return true;
    }

    private bool CanMove(ShellWindow source, int index, ShellWindow destination, int insertion)
    {
        if (Environment.CurrentManagedThreadId != _uiThreadId || _disposed || _disposeRequested || _moving ||
            !_windows.Contains(source) || !_windows.Contains(destination) || source.IsDisposed || destination.IsDisposed ||
            !ReferenceEquals(source.Group, this) || !ReferenceEquals(destination.Group, this) ||
            index < 0 || index >= source.TabHost.TabCount || insertion < 0 || insertion > destination.TabHost.TabCount)
            return false;
        var page = source.TabHost.TabPages[index];
        return page.Tag is ShellSessionTab tab && ReferenceEquals(tab.Host, source) &&
            !page.IsDisposed && tab.View.IsReady && tab.AttachmentCompleted;
    }

    public ShellWindow? PopOut(ShellWindow source, int index, Point screenPoint)
    {
        if (!CanMove(source, index, source, index)) return null;
        if (source.TabHost.TabCount == 1)
        {
            Position(source, screenPoint);
            source.Present();
            return source;
        }
        ShellWindow? destination = null;
        try
        {
            destination = new ShellWindow(this);
            Position(destination, screenPoint);
            if (!TryMoveTab(source, index, destination, 0)) return null;
            destination.Present();
            var result = destination;
            destination = null; // The registered peer retains presentation ownership.
            return result;
        }
        finally { destination?.Dispose(); }
    }

    private static void Position(ShellWindow window, Point screenPoint)
    {
        var area = Screen.FromPoint(screenPoint).WorkingArea;
        window.StartPosition = FormStartPosition.Manual;
        window.Location = new Point(Math.Clamp(screenPoint.X, area.Left, Math.Max(area.Left, area.Right - window.Width)),
            Math.Clamp(screenPoint.Y, area.Top, Math.Max(area.Top, area.Bottom - window.Height)));
    }

    // Native parent disposal cannot run halfway through synchronous reparenting.
    internal bool DeferClose(ShellWindow window)
    {
        if (!_moving) return false;
        _deferredClosures.Add(window);
        return true;
    }

    private void ClosePresentation()
    {
        if (_disposed) return;
        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            // The group timer already dispatches on its UI thread, even before
            // a peer has an HWND. Never enumerate or dispose UI peers off-thread.
            _disposeRequested = true;
            return;
        }
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_moving) { _disposeRequested = true; return; }
        _disposed = true;
        Context.ShellPresentationInvalidated -= ClosePresentation;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _timer.Dispose();
        foreach (var window in _windows.ToArray()) window.Dispose();
        _windows.Clear();
        _deferredClosures.Clear();
        _mostRecent = null;
        Closed?.Invoke();
        Closed = null;
    }
}
