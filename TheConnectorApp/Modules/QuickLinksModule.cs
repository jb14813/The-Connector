using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// Owns QB/AP/FlightAware quick-link orchestration, AssistantManager lifecycle,
/// credential resolution, and the busy guard. Form1 retains only thin click wrappers,
/// icon painting, and status-dot rendering.
/// </summary>
internal sealed class QuickLinksModule : IDisposable
{
    private readonly SynchronizationContext? _syncCtx;
    private IAssistantManager? _assistant;
    private Action? _assistantStateChangedHandler;
    private bool _busy;
    private bool _disposed;

    // Credential state — replaces _quickbaseUsername/_assetPandaUsername + ResolveAssistantCreds from Form1.
    private string _qbUser = string.Empty;
    private string _qbPass = string.Empty;
    private string _apUser = string.Empty;
    private string _apPass = string.Empty;

    public QuickLinksModule(SynchronizationContext? syncCtx)
    {
        _syncCtx = syncCtx;
    }

    // ── Public state ──────────────────────────────────────────────
    public bool IsBusy => _busy;
    public bool QbReady => _assistant?.QuickbaseButtonsEnabled ?? false;
    public bool ApReady => _assistant?.AssetPandaButtonsEnabled ?? false;
    public bool QbIndicatorHealthy => _assistant?.QuickbaseButtonsEnabled ?? false;
    public bool ApIndicatorHealthy => _assistant?.AssetPandaButtonsEnabled ?? false;
    public bool HasQbCreds => _assistant?.HasQuickbaseCreds ?? false;
    public bool HasApCreds => _assistant?.HasAssetCreds ?? false;

    public event Action? SessionStatusChanged;
    public event Action? BusyChanged;
    public event Action<string, string, bool>? MessageRequested;

    // ── AssistantManager lifecycle ────────────────────────────────
    public void InitializeAssistant(IAssistantManager assistant)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(QuickLinksModule));
        ArgumentNullException.ThrowIfNull(assistant);
        if (ReferenceEquals(_assistant, assistant)) return;
        if (_assistant is not null)
        {
            if (_assistantStateChangedHandler is not null)
                _assistant.SessionStateChanged -= _assistantStateChangedHandler;
            _assistant.Dispose();
        }
        _assistant = assistant;
        _assistantStateChangedHandler = () => OnSessionStateChanged(assistant);
        _assistant.SessionStateChanged += _assistantStateChangedHandler;
    }

    public void SetCredentials(string qbUser, string qbPass, string apUser, string apPass)
    {
        _qbUser = qbUser ?? string.Empty;
        _qbPass = qbPass ?? string.Empty;
        _apUser = apUser ?? string.Empty;
        _apPass = apPass ?? string.Empty;
    }

    public async Task WarmUpAsync()
    {
        var assistant = Volatile.Read(ref _assistant);
        if (assistant is null || Volatile.Read(ref _disposed)) return;

        await assistant.InitializeAsync();
        if (!IsCurrentAssistant(assistant)) return;

        RaiseSessionStatusChanged(assistant);
        assistant.UpdateCredentials(_qbUser, _qbPass, _apUser, _apPass);
        if (string.IsNullOrWhiteSpace(_qbUser) && string.IsNullOrWhiteSpace(_apUser)) return;

        try { await assistant.EnsureSessionsAsync(); }
        catch (Exception ex)
        {
            if (IsCurrentAssistant(assistant))
                AssistantLogger.Error("Session warm-up failed", ex);
        }
        if (!IsCurrentAssistant(assistant)) return;

        RaiseSessionStatusChanged(assistant);
    }

    public async Task ReinitializeSessionsAsync()
    {
        var assistant = Volatile.Read(ref _assistant);
        if (assistant is null || Volatile.Read(ref _disposed)) return;

        assistant.UpdateCredentials(_qbUser, _qbPass, _apUser, _apPass);
        if (string.IsNullOrWhiteSpace(_qbUser) && string.IsNullOrWhiteSpace(_apUser))
        {
            if (IsCurrentAssistant(assistant)) RaiseSessionStatusChanged(assistant);
            return;
        }

        try { await assistant.EnsureSessionsAsync(); }
        catch (Exception ex)
        {
            if (IsCurrentAssistant(assistant))
                AssistantLogger.Error("Session warm-up failed", ex);
        }
        if (!IsCurrentAssistant(assistant)) return;

        RaiseSessionStatusChanged(assistant);
    }

    // ── Quick-link launches ──────────────────────────────────────
    public async Task LaunchQuickbaseAsync(string tableKey, string tail)
    {
        var assistant = Volatile.Read(ref _assistant);
        if (assistant is null || Volatile.Read(ref _disposed))
        {
            if (!Volatile.Read(ref _disposed))
                MessageRequested?.Invoke("Assistant is not initialized.", "Assistant Error", true);
            return;
        }
        if (string.IsNullOrWhiteSpace(_qbUser) || string.IsNullOrWhiteSpace(_qbPass))
        {
            MessageRequested?.Invoke("Enter Quickbase credentials in the QB+AP page first.", "Credentials Required", false);
            return;
        }

        assistant.UpdateCredentials(_qbUser, _qbPass, _apUser, _apPass);
        try
        {
            await RunBusyAsync(
                async () => await assistant.OpenQuickbaseAsync(tableKey, tail),
                assistant);
        }
        catch (Exception ex)
        {
            if (IsCurrentAssistant(assistant))
            {
                AssistantLogger.Error("Quick link launch failed", ex);
                MessageRequested?.Invoke(ex.Message, "Assistant Error", true);
            }
        }
    }

    public async Task LaunchAssetPandaAsync(string tail, bool assetItems = false)
    {
        var assistant = Volatile.Read(ref _assistant);
        if (assistant is null || Volatile.Read(ref _disposed))
        {
            if (!Volatile.Read(ref _disposed))
                MessageRequested?.Invoke("Assistant is not initialized.", "Assistant Error", true);
            return;
        }
        if (string.IsNullOrWhiteSpace(_apUser) || string.IsNullOrWhiteSpace(_apPass))
        {
            MessageRequested?.Invoke("Enter AssetPanda credentials in the QB+AP page first.", "Credentials Required", false);
            return;
        }

        assistant.UpdateCredentials(_qbUser, _qbPass, _apUser, _apPass);
        try
        {
            await RunBusyAsync(
                async () => await assistant.OpenAssetPandaAsync(tail, assetItems),
                assistant);
        }
        catch (Exception ex)
        {
            if (IsCurrentAssistant(assistant))
            {
                AssistantLogger.Error("Quick link launch failed", ex);
                MessageRequested?.Invoke(ex.Message, "Assistant Error", true);
            }
        }
    }

    public async Task LaunchFlightAwareAsync(string tail)
    {
        var assistant = Volatile.Read(ref _assistant);
        if (assistant is null || Volatile.Read(ref _disposed))
        {
            if (!Volatile.Read(ref _disposed))
                MessageRequested?.Invoke("Assistant is not initialized.", "Assistant Error", true);
            return;
        }

        try
        {
            await RunBusyAsync(
                async () => await assistant.OpenFlightAwareAsync(tail),
                assistant);
        }
        catch (Exception ex)
        {
            if (IsCurrentAssistant(assistant))
            {
                AssistantLogger.Error("Quick link launch failed", ex);
                MessageRequested?.Invoke(ex.Message, "Assistant Error", true);
            }
        }
    }

    // ── Busy guard ───────────────────────────────────────────────
    private async Task RunBusyAsync(Func<Task> action, IAssistantManager assistant)
    {
        if (!IsCurrentAssistant(assistant)) return;
        if (_busy)
        {
            // 2026-04-26: silent return without a log made every "click did nothing"
            // symptom indistinguishable from "click never reached us". Log the skip
            // so the next mystery hang has a paper trail. No user-facing popup —
            // the user already knows nothing happened; this is for the log only.
            AssistantLogger.Info("Quick link click skipped — another launch is already in progress");
            return;
        }
        _busy = true;
        RaiseBusyChanged(assistant);
        try
        {
            await action();
        }
        finally
        {
            _busy = false;
            if (IsCurrentAssistant(assistant))
            {
                RaiseBusyChanged(assistant);
                RaiseSessionStatusChanged(assistant);
            }
        }
    }

    // ── Internal helpers ─────────────────────────────────────────
    private void OnSessionStateChanged(IAssistantManager assistant)
    {
        RaiseSessionStatusChanged(assistant);
    }

    private bool IsCurrentAssistant(IAssistantManager assistant) =>
        !Volatile.Read(ref _disposed) &&
        ReferenceEquals(Volatile.Read(ref _assistant), assistant);

    private void PostToUi(Action action)
    {
        if (_syncCtx != null)
        {
            _syncCtx.Post(_ =>
            {
                try { action(); }
                catch (Exception ex) { AssistantLogger.Error("QuickLinksModule UI callback failed", ex); }
            }, null);
        }
        else
        {
            action();
        }
    }

    private void RaiseSessionStatusChanged(IAssistantManager assistant) =>
        PostToUi(() =>
        {
            if (IsCurrentAssistant(assistant)) SessionStatusChanged?.Invoke();
        });
    private void RaiseBusyChanged(IAssistantManager assistant) =>
        PostToUi(() =>
        {
            if (IsCurrentAssistant(assistant)) BusyChanged?.Invoke();
        });

    // ── Dispose ──────────────────────────────────────────────────
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_assistant is not null)
        {
            if (_assistantStateChangedHandler is not null)
                _assistant.SessionStateChanged -= _assistantStateChangedHandler;
        }
        _assistant?.Dispose();
        _assistant = null;
        _assistantStateChangedHandler = null;
    }
}
