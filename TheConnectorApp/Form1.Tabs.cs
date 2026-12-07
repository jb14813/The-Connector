namespace TheConnectorApp;

public partial class Form1
{
    private ConnectionContext ActiveContext
    {
        get
        {
            if (_activeTabIndex < 0 || _activeTabIndex >= _contexts.Count)
                throw new InvalidOperationException(
                    $"No active tab (index={_activeTabIndex}, count={_contexts.Count})");
            return _contexts[_activeTabIndex];
        }
    }

    // 2026-06-02: non-throwing access to the active context. ActiveContext's
    // getter throws by design — a useful invariant for the ~80 user-action call
    // sites. But a few coordinator event handlers (reached via
    // UpdateSessionButtons) can fire during the brief teardown window where
    // _activeTabIndex is transiently -1 (mid-CloseTab, Form1.Tabs.cs) or
    // _contexts has been cleared (form close). Those callers use this to skip
    // cleanly instead of tripping the invariant.
    private bool TryGetActiveContext(out ConnectionContext context)
    {
        if (_activeTabIndex >= 0 && _activeTabIndex < _contexts.Count)
        {
            context = _contexts[_activeTabIndex];
            return true;
        }
        context = null!;
        return false;
    }

    private void RefreshTabStrip()
    {
        _tabStrip?.SetTabs(_contexts.Select((ctx, i) => new TabInfo
        {
            Label = ComputeTabDisplayLabel(ctx, i),
            IsActive = (i == _activeTabIndex)
        }).ToList());
    }

    private void CreateBlankTab()
    {
        // 2026-06-02: reuse the strip's own MaxTabs (DeviceDpi-scaled) instead of
        // an unscaled /60 here. The old local cap diverged from the strip's cap
        // above 100% DPI; since the strip hides "+" at its cap, this redundant
        // guard now agrees with it. MaxTabs floors at 1, so the first tab is
        // always allowed even before the strip is laid out (Width==0).
        int maxTabs = _tabStrip?.MaxTabs ?? 8;
        if (_contexts.Count >= maxTabs) return;

        var ctx = new ConnectionContext(
            SynchronizationContext.Current,
            _processLauncher,
            _portManager);

        ctx.UpdateSettings(BuildCurrentSettings());
        if (_quickLinksModule != null)
            ctx.RegisterQuickLinksModule(_quickLinksModule);

        SubscribeGlobal(ctx);
        _contexts.Add(ctx);
        _tabOverrideEntries.Add(null);   // 2026-05-08: parallel slot
        _tabSelectedCsvEntries.Add(null); // 2026-05-11 (v7.0.11): parallel cache slot
        _tabSelectionKinds.Add(TabSelectionKind.Aircraft); // 2026-09-09 (v7.9.2): keep parallel
        SwitchTab(_contexts.Count - 1);
        RefreshTabStrip();
    }

    private void SwitchTab(int index)
    {
        if (index < 0 || index >= _contexts.Count) return;

        bool activeTabChanged = index != _activeTabIndex;
        if (activeTabChanged)
        {
            ClearFleetTrackerSelectionHighlight();
        }

        if (_activeTabIndex >= 0 && _activeTabIndex < _contexts.Count)
            UnsubscribeActive(_contexts[_activeTabIndex]);

        _activeTabIndex = index;
        SubscribeActive(ActiveContext);

        // Clear search and rebind full list (non-mutating)
        _suppressSearchChanged = true;
        searchBox.Text = string.Empty;
        _suppressSearchChanged = false;
        RefreshTailDropdown(string.Empty, isUserFiltering: false, forceWhenLocked: true, updateButtons: false);

        // Restore dropdown from active context's tail
        _suppressTailSelectionChanged = true;
        try
        {
            if (ActiveContext.Tail is not null)
            {
                // 2026-05-11 (v7.0.7): use the shared resolver so two
                // SN-Orphan tabs rehydrate to the correct entry per IP.
                var match = ResolveContextCsvEntry(ActiveContext);
                // 2026-09-09 (v7.9.4): a Copy selection lives only in the tab's
                // cache slot; RefreshTailDropdown above appended it to the list.
                if (match is null
                    && index < _tabSelectedCsvEntries.Count
                    && _tabSelectedCsvEntries[index] is { } cachedRow
                    && tailDropdown.DataSource is List<TailEntry> rows
                    && rows.Contains(cachedRow))
                {
                    match = cachedRow;
                }
                if (match != null)
                    tailDropdown.SelectedItem = match;
                else
                    tailDropdown.SelectedIndex = -1;
                _currentTailEntry = ResolveActiveEntry(tailDropdown.SelectedItem as TailEntry);
                // Prefer the IP the context is actually using; fall back to the
                // CSV value only when the context has no validated IP yet.
                _currentTargetIp = ActiveContext.TargetIp ?? _currentTailEntry?.Ip;
            }
            else
            {
                tailDropdown.SelectedIndex = -1;
                _currentTailEntry = ResolveActiveEntry(null);
                _currentTargetIp = null;
            }
        }
        finally
        {
            _suppressTailSelectionChanged = false;
        }

        // Redraw from durable display state
        _lastAppState = ActiveContext.CurrentState;
        UpdateSessionButtons();
        OnStatusChanged(ActiveContext.StatusText, ActiveContext.StatusKind);
        OnPingTimeChanged(ActiveContext.LastPingMs);
        if (ActiveContext.IsAnimating)
            StartWorkingAnimation(ActiveContext.AnimationPrefix!);
        else
            StopWorkingAnimation();

        UpdateAssistantIndicators();
        ipBox.Text = _currentTargetIp ?? string.Empty;
        // 2026-05-08: re-render dropdown/box visibility for the new active tab
        // before the glyph/enabled refresh; otherwise an Editing or Override-
        // displayed tab's boxes bleed onto a Normal tab.
        SyncTailEditDisplayForActiveTab();
        UpdateTailEditButtonState();
        RefreshTabStrip();
    }

    private bool _closingTab;

    private void CloseTab(int index)
    {
        if (_closingTab) return;
        if (_contexts.Count <= 1) return;
        if (index < 0 || index >= _contexts.Count) return;
        _closingTab = true;
        try
        {

        var ctx = _contexts[index];

        // Confirm if the tab has an active connection or operation
        var state = ctx.CurrentState;
        if (state.SshConnected || ctx.IsPinging || ctx.IsConnecting)
        {
            var tailLabel = ComputeTabDisplayLabel(ctx, index);
            if (!_messagingModule.Confirm(
                "Close Tab",
                $"Tab \"{tailLabel}\" has an active connection.\n\n" +
                "Yes = disconnect and close tab\n" +
                "No = keep tab open"))
                return;

            // Re-resolve index after dialog — message pump may have changed state
            // (a reentrant CloseTab during the dialog could shift indices)
            index = _contexts.IndexOf(ctx);
            if (index < 0) return;
            if (ctx.CurrentState.SshConnected) ctx.RequestDisconnect();
        }

        bool isActive = (index == _activeTabIndex);

        if (isActive)
        {
            UnsubscribeActive(ctx);
        }

        CloseNativeShell(ctx);
        UnsubscribeGlobal(ctx);
        ctx.Dispose();
        _contexts.RemoveAt(index);
        _tabOverrideEntries.RemoveAt(index);   // 2026-05-08: keep parallel
        _tabSelectedCsvEntries.RemoveAt(index); // 2026-05-11 (v7.0.11): keep parallel
        _tabSelectionKinds.RemoveAt(index); // 2026-09-09 (v7.9.2): keep parallel

        if (isActive)
        {
            int newActive = Math.Min(index, _contexts.Count - 1);
            _activeTabIndex = -1;
            SwitchTab(newActive);
        }
        else if (index < _activeTabIndex)
        {
            _activeTabIndex--;
        }
        RefreshTabStrip();
        }
        finally { _closingTab = false; }
    }

    private int FindTabByTail(string tail)
    {
        for (int i = 0; i < _contexts.Count; i++)
        {
            if (string.Equals(_contexts[i].Tail, tail, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private int FindTabByTargetIp(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var candidate)) return -1;

        for (int i = 0; i < _contexts.Count; i++)
        {
            if (i == _activeTabIndex) continue;
            if (System.Net.IPAddress.TryParse(_contexts[i].TargetIp, out var existing)
                && existing.Equals(candidate))
                return i;
        }
        return -1;
    }
}
