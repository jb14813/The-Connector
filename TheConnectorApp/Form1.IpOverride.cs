namespace TheConnectorApp;

// Live tail-IP edit (v6.8: per-tab override owned by ConnectionContext).
// Spec: docs/superpowers/specs/2026-04-28-v6.8-tab-owned-override-and-ip-collision-design.md
public partial class Form1
{
    // 2026-04-28: Re-entry guard. CommitIpEdit calls SelectTail, which fires
    // coordinator events → Form1.OnStateChanged → UpdateSessionButtons →
    // focus dance (ActiveControl=null then RestoreSavedFocusIfMainWindowIsActive).
    // The focus dance can shift focus back through ipBox briefly, re-firing
    // ipBox.Leave on an unrelated tick → re-enters CommitIpEdit → unbounded
    // recursion → stack overflow inside the WinForms text-rendering layer
    // (faulting module TextShaping.dll, exception 0xc00000fd). v6.7.3 hard
    // crash on first edit → Connect.
    private bool _committingIpEdit;

    // 2026-05-10 (v7.0.4): tail edit, IP edit, and CSV refresh share one gate:
    // IsSelectionLocked AND IpRefreshProtection. The IsSelectionLocked side
    // catches active SSH/RDP connection attempts plus IsAutoRecovering and the
    // SSH session flags; the phase side catches phase-only states. Belt and
    // suspenders. Earlier comment claiming IsSelectionLocked misses Recovering
    // is no longer true — IsAutoRecovering is already in the predicate.
    private bool CanEditActiveTabIp() =>
        _activeTabIndex >= 0 &&
        _currentTailEntry is not null &&
        !ActiveContext.IsSelectionLocked &&
        !IpRefreshProtection.IsProtected(ActiveContext.Phase) &&
        !(_quickLinksModule?.IsBusy ?? false);

    // Active-tab-only by design. Other tabs keep their captured TargetIp and
    // manual override when this tab refreshes.
    private bool CanRefreshCsv() =>
        !ActiveContext.IsSelectionLocked &&
        !IpRefreshProtection.IsProtected(ActiveContext.Phase) &&
        !(_quickLinksModule?.IsBusy ?? false);

    private void InitializeIpOverrideEditing()
    {
        ipBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                // Suppress so Enter doesn't beep or trigger a default-button click.
                e.Handled = true;
                e.SuppressKeyPress = true;
                CommitIpEdit();
            }
        };
        ipBox.Leave += (_, _) => CommitIpEdit();
    }

    private void UpdateIpBoxReadOnly()
    {
        ipBox.ReadOnly = !CanEditActiveTabIp();
    }

    private void CommitIpEdit()
    {
        // ReadOnly is the user-visible gate; this is defense-in-depth in case
        // an event fires before UpdateIpBoxReadOnly catches up.
        if (ipBox.ReadOnly) return;
        if (_currentTailEntry is null) return;
        // Re-entry guard — see _committingIpEdit comment above.
        if (_committingIpEdit) return;
        _committingIpEdit = true;
        try { CommitIpEditCore(); }
        finally { _committingIpEdit = false; }
    }

    private void CommitIpEditCore()
    {
        if (_currentTailEntry is null) return;

        var raw = ipBox.Text.Trim();
        var current = _currentTargetIp ?? string.Empty;
        // No-op equality avoids a needless SelectTail call (which would reset
        // phase, including any prior Ready state).
        if (string.Equals(raw, current, StringComparison.Ordinal)) return;

        var tail = _currentTailEntry.Tail;
        var isWindowsTail = !_currentTailEntry.IsSnSerial;

        if (raw.Length == 0)
        {
            // Empty + no override → silent restore. Avoids invalidating prior
            // ping/ready state when there's nothing to undo.
            if (!ActiveContext.HasManualIpOverride)
            {
                ipBox.Text = current;
                return;
            }

            int collidingTab = FindTabByTargetIp(_currentTailEntry.Ip);
            if (collidingTab >= 0)
            {
                SwitchTab(collidingTab);
                return;
            }

            // Empty + had override → drop it, re-apply baseline value. SelectTail
            // resets phase, which is correct: Ready belonged to the override IP
            // and is now stale.
            ClearStaleSelectionUi();
            // 2026-05-08: Preserve any active tail override. Plain SelectTail
            // would clear _hasManualTailOverride, putting Form1's
            // _tabOverrideEntries[active] and the context flag out of sync.
            // For a tail-overridden tab, _currentTailEntry.Ip is the synthesized
            // IP (captured at tail-override commit), which is the right baseline.
            if (ActiveContext.HasManualTailOverride)
            {
                ActiveContext.SelectTailWithManualOverride(
                    tail, _currentTailEntry.Ip, isWindowsTail);
            }
            else
            {
                ActiveContext.SelectTail(tail, _currentTailEntry.Ip, isWindowsTail);
            }
            _currentTargetIp = ActiveContext.TargetIp;
            ipBox.Text = _currentTargetIp ?? string.Empty;
            // 2026-09-09 (v7.9.2): an IP edit is user input, not a Copy input;
            // the tab is no longer a Copy selection (spec §9). Repaint so the
            // Quick Links return even if no state refresh fires.
            SetActiveTabSelectionKind(TabSelectionKind.Aircraft);
            UpdateQuickLinkButtons(_currentTailEntry is not null);
            return;
        }

        if (!System.Net.IPAddress.TryParse(raw, out _))
        {
            ipBox.Text = current;
            statusLabel.Text = "Invalid IP address";
            statusLabel.ForeColor = Color.DarkRed;
            return;
        }

        int existingTab = FindTabByTargetIp(raw);
        if (existingTab >= 0)
        {
            SwitchTab(existingTab);
            return;
        }

        // The context records the override and SelectTailCore resets phase,
        // invalidating any prior Ready state from the previous IP.
        ClearStaleSelectionUi();
        ActiveContext.SelectTailWithManualIpOverride(tail, raw, isWindowsTail);
        _currentTargetIp = ActiveContext.TargetIp;
        ipBox.Text = _currentTargetIp ?? string.Empty;
        // 2026-09-09 (v7.9.2): an IP edit is user input, not a Copy input;
        // the tab is no longer a Copy selection (spec §9). Repaint so the
        // Quick Links return even if no state refresh fires.
        SetActiveTabSelectionKind(TabSelectionKind.Aircraft);
        UpdateQuickLinkButtons(_currentTailEntry is not null);
    }

    // Mirrors the status/animation/ping-time reset that the dropdown
    // SelectedIndexChanged path performs before its own SelectTail call
    // (Form1.cs:549-557). Without this, an edit while the tab is Ready
    // leaves stale "Ready!" text under a freshly-Idle phase.
    private void ClearStaleSelectionUi()
    {
        statusLabel.Text = string.Empty;
        StopWorkingAnimation();
        _dotIndex = 0;
        pingTimeLabel.Text = string.Empty;
    }
}
