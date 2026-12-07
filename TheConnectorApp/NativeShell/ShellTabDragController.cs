using System.Runtime.InteropServices;

namespace TheConnectorApp.NativeShell;

/// <summary>UI-thread OLE gesture state. Only a random, short-lived ID crosses drag data.</summary>
internal sealed class ShellTabDragController : IDisposable
{
    private const string DragFormat = "TheConnector.ShellTab.Move.7.8.2";
    private readonly ShellWindow _source;
    private readonly int _uiThread = Environment.CurrentManagedThreadId;
    private ShellSessionTab? _tab;
    private string? _token;
    private bool _startedEnded;
    private bool _startedAvailable;
    private long _invalidationRevision;
    private bool _released;
    private bool _committed;
    private volatile bool _cancelled;
    private bool _disposed;
    private long _lastScroll;

    public ShellTabDragController(ShellWindow source)
    {
        _source = source;
        var strip = source.TabStrip;
        strip.AllowDrop = true;
        strip.TabDragStarted += StartDrag;
        strip.QueryContinueDrag += ContinueDrag;
        strip.DragEnter += DragOver;
        strip.DragOver += DragOver;
        strip.DragDrop += Drop;
        strip.DragLeave += DragLeave;
        source.Group.Context.ShellPresentationInvalidated += Cancel;
    }

    private DataObject? BeginDrag(int index)
    {
        if (_disposed || _token is not null || Environment.CurrentManagedThreadId != _uiThread ||
            _source.IsDisposed || index < 0 || index >= _source.TabHost.TabCount) return null;
        var page = _source.TabHost.TabPages[index];
        if (page.Tag is not ShellSessionTab tab || !ReferenceEquals(tab.Host, _source) ||
            page.IsDisposed || !tab.View.IsReady || !tab.AttachmentCompleted) return null;
        _tab = tab;
        _invalidationRevision = _source.Group.Context.ShellSessions.InvalidationRevision;
        _startedEnded = tab.Session?.State == ShellSessionState.Ended;
        _startedAvailable = _source.Group.Context.ShellSessions.IsAvailable;
        _cancelled = _released = _committed = false;
        _token = Guid.NewGuid().ToString("N");
        var data = new DataObject();
        data.SetData(DragFormat, false, _token);
        return data;
    }

    private void StartDrag(int index, Point screenPoint)
    {
        var data = BeginDrag(index);
        if (data is null) return;
        try
        {
            // OLE pumps the UI thread; the existing group timer continues its bounded drain.
            var result = _source.TabStrip.DoDragDrop(data, DragDropEffects.Move);
            FinishDrag(result, Control.MousePosition);
        }
        finally { ClearDrag(); }
    }

    private bool IsLive()
    {
        if (_disposed || _cancelled || _committed || _token is null || _tab is null ||
            Environment.CurrentManagedThreadId != _uiThread || _source.IsDisposed ||
            !ReferenceEquals(_tab.Host, _source) || _tab.Page.IsDisposed ||
            !_source.TabHost.TabPages.Contains(_tab.Page) || !_tab.View.IsReady || !_tab.AttachmentCompleted)
            return false;
        if (_invalidationRevision != _source.Group.Context.ShellSessions.InvalidationRevision ||
            (!_startedEnded && _tab.Session?.State == ShellSessionState.Ended) ||
            (_startedAvailable && !_source.Group.Context.ShellSessions.IsAvailable))
        {
            _cancelled = true;
            return false;
        }
        return true;
    }

    private void ContinueDrag(object? sender, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed || e.Action == DragAction.Cancel || !IsLive())
        {
            _cancelled = true;
            e.Action = DragAction.Cancel;
            ClearHighlights();
        }
        else if ((e.KeyState & 1) == 0)
        {
            _released = true;
            e.Action = DragAction.Drop;
        }
    }

    private void FinishDrag(DragDropEffects effect, Point screenPoint)
    {
        try
        {
            // None alone does NOT mean outside: Escape, rejected targets and source loss also return None.
            if (!_committed && effect == DragDropEffects.None && _released && IsLive() && !IsConnectorWindow(screenPoint))
                _source.Group.PopOut(_source, _source.TabHost.TabPages.IndexOf(_tab!.Page), screenPoint);
        }
        finally { ClearDrag(); }
    }

    private static ShellTabDragController? Resolve(IDataObject? data)
    {
        if (data?.GetDataPresent(DragFormat, false) != true || data.GetData(DragFormat, false) is not string token) return null;
        // No global session registry: the payload resolves only to a live peer's current gesture.
        foreach (var window in Application.OpenForms.OfType<ShellWindow>())
        {
            var controller = window.DragController;
            if (controller._token == token && controller.IsLive()) return controller;
        }
        return null;
    }

    private int TargetGap(ShellTabDragController origin, Point screenPoint)
    {
        if (_disposed || _source.IsDisposed || !ReferenceEquals(origin._source.Group.Context, _source.Group.Context) ||
            !ReferenceEquals(origin._source.Group, _source.Group) || RootAt(screenPoint) != _source.Handle ||
            !_source.TabStrip.RectangleToScreen(_source.TabStrip.ClientRectangle).Contains(screenPoint)) return -1;
        return _source.TabStrip.GetInsertionGap(_source.TabStrip.PointToClient(screenPoint));
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        var origin = Resolve(e.Data);
        var point = new Point(e.X, e.Y);
        int gap = origin is null ? -1 : TargetGap(origin, point);
        if (origin is not null && ReferenceEquals(origin._source.Group, _source.Group) && RootAt(point) == _source.Handle &&
            Environment.TickCount64 - _lastScroll >= 250)
        {
            _source.TabStrip.ScrollDuringDrag(_source.TabStrip.PointToClient(point));
            _lastScroll = Environment.TickCount64;
            gap = TargetGap(origin, point);
        }
        _source.TabStrip.ShowInsertionGap(gap);
        if (gap >= 0 && (e.AllowedEffect & DragDropEffects.Move) != 0) e.Effect = DragDropEffects.Move;
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        _source.TabStrip.ShowInsertionGap(-1);
        var origin = Resolve(e.Data);
        if (origin is null || (e.AllowedEffect & DragDropEffects.Move) == 0) return;
        int gap = TargetGap(origin, new Point(e.X, e.Y));
        if (gap < 0 || !origin.IsLive()) return;
        // Commit synchronously against the same live page; the group revalidates membership/readiness.
        if (origin._source.Group.TryMoveTab(origin._source,
            origin._source.TabHost.TabPages.IndexOf(origin._tab!.Page), _source, gap))
        {
            origin._committed = true;
            e.Effect = DragDropEffects.Move;
            _source.Present();
        }
    }

    private void DragLeave(object? sender, EventArgs e) => _source.TabStrip.ShowInsertionGap(-1);
    private void Cancel() => _cancelled = true; // Context invalidation may arrive off-thread.

    private static IntPtr RootAt(Point point) => GetAncestor(WindowFromPoint(point), 2);
    private static bool IsConnectorWindow(Point point)
    {
        var root = RootAt(point);
        if (root == IntPtr.Zero) return false;
        // A window disappearing during lookup is an ambiguous drop, not proof of an outside target.
        return GetWindowThreadProcessId(root, out uint process) == 0 || process == Environment.ProcessId;
    }

    private static void ClearHighlights()
    {
        foreach (var window in Application.OpenForms.OfType<ShellWindow>()) window.TabStrip.ShowInsertionGap(-1);
    }

    private void ClearDrag()
    {
        _token = null;
        _tab = null;
        ClearHighlights();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = _cancelled = true;
        var strip = _source.TabStrip;
        strip.TabDragStarted -= StartDrag;
        strip.QueryContinueDrag -= ContinueDrag;
        strip.DragEnter -= DragOver;
        strip.DragOver -= DragOver;
        strip.DragDrop -= Drop;
        strip.DragLeave -= DragLeave;
        _source.Group.Context.ShellPresentationInvalidated -= Cancel;
        ClearDrag();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
