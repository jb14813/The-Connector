using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace TheConnectorApp;

// Manual tail/serial override (per-tab, in-place edit).
// Spec: docs/superpowers/specs/2026-05-08-manual-tail-serial-override-design.md
// Mirrors the IP-override pattern in Form1.IpOverride.cs.
public partial class Form1
{
    // 2026-05-08: Re-entry guard. CommitTailEdit calls SelectTailWithManualOverride,
    // which fires coordinator events → Form1.OnStateChanged → UpdateSessionButtons
    // → focus dance. The focus dance can briefly shift focus back through one of
    // the edit boxes, re-firing Leave on an unrelated tick → re-enters
    // CommitTailEdit → unbounded recursion → stack overflow inside WinForms text
    // shaping (faulting module TextShaping.dll). Same v6.7.3 failure mode as the
    // IP-edit path; the guard pattern is identical.
    private bool _committingTailEdit;

    // True while the user has the boxes editable (between pencil click and
    // commit/Enter/Leave). Drives display-state branching in
    // UpdateTailEditButtonState — see spec "Display states".
    private bool _tailEditModeActive;

    // 2026-05-10 (v7.0.6): Re-entry guard for the TextChanged paste sanitizer.
    // The sanitizer rewrites serialEditBox.Text after stripping non-digits;
    // that assignment fires TextChanged again, which would loop without this
    // guard.
    private bool _sanitizingSerialText;

    // 2026-05-10 (v7.0.6): ASCII '0'-'9' only. char.IsDigit would also accept
    // non-ASCII digit forms (Arabic-Indic, Devanagari, etc.) which the SN-
    // contract does not allow. Used by KeyPress filter, TextChanged paste
    // sanitizer, and the compose-time sanitize in CommitTailEditCore.
    private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    // 2026-05-08: Re-render the tail-row display state for the new active tab.
    // SwitchTab calls this after _currentTailEntry is resolved. UpdateTailEditButtonState
    // only updates glyph/enabled — it does not toggle dropdown/box visibility,
    // so without this, override-displayed or editing boxes from one tab can bleed
    // visually onto another. Also clears _tailEditModeActive so any deferred
    // CommitTailEditIfBothLeft from the prior tab no-ops.
    private void SyncTailEditDisplayForActiveTab()
    {
        if (_activeTabIndex < 0) return;
        var hasOverride = _activeTabIndex < _tabOverrideEntries.Count
            && _tabOverrideEntries[_activeTabIndex] is not null;
        if (hasOverride) ExitToOverrideDisplayed();
        else ExitToNormal();
    }

    private void InitializeTailOverrideEditing()
    {
        tailEditBox.KeyDown += OnTailEditKeyDown;
        tailEditBox.Leave += (_, _) => CommitTailEditIfBothLeft();
        serialEditBox.KeyDown += OnTailEditKeyDown;
        serialEditBox.Leave += (_, _) => CommitTailEditIfBothLeft();

        // 2026-05-10 (v7.0.6): digit-only input filter for the suffix box.
        // KeyPress swallows non-digit typed characters (no SystemSound beep
        // because e.Handled = true short-circuits the default beep path).
        // Control keys (Backspace, Delete, arrow keys handled elsewhere) pass
        // through.
        serialEditBox.KeyPress += (sender, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !IsAsciiDigit(e.KeyChar))
            {
                e.Handled = true;
            }
        };

        // Paste sanitizer — strips non-digits if the user pastes "SN-005" or
        // "abc123". Cursor position preserved at end-of-text after sanitize.
        // _sanitizingSerialText is the re-entry guard for the reassignment
        // (which fires TextChanged again).
        serialEditBox.TextChanged += (sender, e) =>
        {
            if (_sanitizingSerialText) return;
            var raw = serialEditBox.Text;
            var digitsOnly = new string(raw.Where(IsAsciiDigit).ToArray());
            if (raw == digitsOnly) return;
            _sanitizingSerialText = true;
            try
            {
                serialEditBox.Text = digitsOnly;
                serialEditBox.SelectionStart = digitsOnly.Length;
            }
            finally { _sanitizingSerialText = false; }
        };
    }

    private void OnTailEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            // Suppress Enter so it doesn't beep or trigger a default-button click.
            e.Handled = true;
            e.SuppressKeyPress = true;
            CommitTailEdit();
        }
    }

    // The "both fields left" guard: focus moving from tailEditBox to serialEditBox
    // (or vice-versa) fires Leave on the source box, but the user is still mid-edit.
    // Only commit when neither edit box has focus.
    //
    // 2026-05-08: BeginInvoke defers the commit by one message-pump tick so a click
    // on the action button (Ping) gets ActionButton_Click on the queue ahead of us.
    // Combined with CommitTailEdit's _tailEditModeActive + IsSelectionLocked guards,
    // a Ping click mid-edit pings pre-edit values, then the deferred commit no-ops
    // because the phase moved to Pinging. Tab-strip clicks similarly resolve via
    // SwitchTab's display-sync clearing _tailEditModeActive before the deferred runs.
    private void CommitTailEditIfBothLeft()
    {
        if (tailEditBox.Focused || serialEditBox.Focused) return;
        BeginInvoke(new Action(CommitTailEdit));
    }

    // Display-state transitions (see spec "Display states" subsection).
    // EnterEditMode is reused for Normal → Editing and Override displayed → Editing.
    private void EnterEditMode()
    {
        if (_currentTailEntry is null) return;
        // Pre-fill from the current entry (CSV-row or prior override).
        // 2026-05-10 (v7.0.6): suffix-only — extractor strips "SN-" from
        // stored serial. Empty / "N/A" stored serials → empty box; snPrefixLabel
        // alongside still shows "SN-" as a hint.
        // 2026-05-11 (v7.0.7): sentinel-row tail pre-fill uses AssetID instead
        // of the literal sentinel string. Per the user's stated workflow:
        // clicking edit on an SN-Orphan or Rochester row means "give this
        // in-install device a short transient identifier." If AssetID is
        // unavailable (test CSV missing the column), fall back to the
        // literal tail — same behavior as v7.0.6.
        var isSentinel = TailEntry.TailIsSentinel(_currentTailEntry.Tail);
        tailEditBox.Text = (isSentinel && !string.IsNullOrEmpty(_currentTailEntry.AssetId))
            ? _currentTailEntry.AssetId
            : _currentTailEntry.Tail;
        serialEditBox.Text = ExtractSerialSuffixForEditing(_currentTailEntry.Serial);
        tailEditBox.ReadOnly = false;
        serialEditBox.ReadOnly = false;
        tailDropdown.Visible = false;
        tailEditBox.Visible = true;
        serialEditBox.Visible = true;
        snPrefixLabel.Visible = true;
        _tailEditModeActive = true;
        tailEditBox.Focus();
        tailEditBox.SelectAll();
    }

    // Exit to Normal — used when commit was a no-op (equality short-circuit on
    // a non-overridden tab) or commit was discarded via FindTabByTail dupe match.
    private void ExitToNormal()
    {
        tailEditBox.Visible = false;
        serialEditBox.Visible = false;
        snPrefixLabel.Visible = false;
        tailDropdown.Visible = true;
        _tailEditModeActive = false;
    }

    // Exit to Override displayed — used after a successful commit OR when commit
    // was a no-op on a tab that already had a prior override (boxes stay visible
    // but read-only, dropdown stays hidden, override slot is preserved).
    private void ExitToOverrideDisplayed()
    {
        // Boxes already visible — just lock them and refresh their text from the
        // committed override values (in case ExitToOverrideDisplayed is called
        // from a discarded edit and we want the prior-override values back).
        if (_currentTailEntry is not null)
        {
            tailEditBox.Text = _currentTailEntry.Tail;
            // 2026-05-10 (v7.0.6): suffix-only — label renders the "SN-" prefix.
            // Writing the full stored serial here would visually duplicate the
            // prefix already shown in snPrefixLabel.
            serialEditBox.Text = ExtractSerialSuffixForEditing(_currentTailEntry.Serial);
        }
        tailEditBox.ReadOnly = true;
        serialEditBox.ReadOnly = true;
        snPrefixLabel.Visible = true;
        tailDropdown.Visible = false;
        tailEditBox.Visible = true;
        serialEditBox.Visible = true;
        _tailEditModeActive = false;
    }

    private void CommitTailEdit()
    {
        // Defense-in-depth — re-entry guard, IP-override pattern.
        if (_committingTailEdit) return;
        // 2026-05-08: ignore stale Leave callbacks after a force-exit from
        // SwitchTab's display-sync or UpdateTailEditButtonState's latch-exit.
        // Without this, a deferred CommitTailEditIfBothLeft could read text
        // from the wrong tab (after switch) or commit after the ping latch
        // already locked the tab.
        if (!_tailEditModeActive) return;
        if (_currentTailEntry is null) return;
        // The tab may have transitioned out of Idle (Ping click mid-edit, or
        // an external state change). We only commit while the gate is open.
        if (ActiveContext.IsSelectionLocked) return;
        _committingTailEdit = true;
        try { CommitTailEditCore(); }
        finally { _committingTailEdit = false; }
    }

    private void CommitTailEditCore()
    {
        // Step 1: read trimmed values and compose the stored serial.
        //   ""   suffix → "" serial (Penta routing)
        //   "005" suffix → "SN-005" serial (Pacific routing)
        // The UI input filter strips non-digits live (wired in Task 7), but a
        // test harness or future caller could write serialEditBox.Text
        // directly and bypass the filter. Re-sanitize here so storage can
        // NEVER contain "SN-<non-digit>" — composition is the last gate
        // before the synthesized TailEntry is built and IsValidSnSerialString
        // is consulted for routing.
        var newTail = tailEditBox.Text.Trim();
        var rawSuffix = serialEditBox.Text.Trim();
        var sanitizedSuffix = new string(rawSuffix.Where(IsAsciiDigit).ToArray());
        string composedSerial = sanitizedSuffix.Length == 0
            ? string.Empty
            : "SN-" + sanitizedSuffix;

        // Step 2: empty Tail rejected.
        if (newTail.Length == 0)
        {
            // Revert boxes from the stored entry — extractor strips the prefix
            // back into the suffix box so the box does not show "SN-005".
            if (_currentTailEntry is not null)
            {
                tailEditBox.Text = _currentTailEntry.Tail;
                serialEditBox.Text = ExtractSerialSuffixForEditing(_currentTailEntry.Serial);
            }
            statusLabel.Text = "Tail required";
            statusLabel.ForeColor = Color.DarkRed;
            return;
        }

        // Step 3: equality short-circuit. Compare composed (stored-shape)
        // values, NOT raw box content — the suffix box never matches a stored
        // "SN-*" form once Task 6 routes EnterEditMode through the extractor.
        var hadOverride = _activeTabIndex >= 0
            && _activeTabIndex < _tabOverrideEntries.Count
            && _tabOverrideEntries[_activeTabIndex] is not null;
        if (string.Equals(newTail, _currentTailEntry!.Tail, StringComparison.Ordinal)
            && string.Equals(composedSerial, _currentTailEntry!.Serial, StringComparison.Ordinal))
        {
            if (hadOverride) ExitToOverrideDisplayed();
            else ExitToNormal();
            return;
        }

        // Step 4: dupe-tail check — switch to existing tab if matched.
        int existingTab = FindTabByTail(newTail);
        if (existingTab >= 0 && existingTab != _activeTabIndex)
        {
            // Discard the edit. Active tab's prior state (override or not) is
            // unchanged; we just navigate away.
            if (hadOverride) ExitToOverrideDisplayed();
            else ExitToNormal();
            SwitchTab(existingTab);
            return;
        }

        SetActiveTabSelectionKind(TabSelectionKind.Aircraft); // 2026-09-09 (v7.9.2): a typed tail is never a Copy selection

        // Step 5: clear stale UI from prior phase before SelectTail call.
        ClearStaleSelectionUi();

        // Step 6: build the synthesized TailEntry from composedSerial.
        var synth = new TailEntry(
            newTail,
            composedSerial,
            _currentTargetIp ?? _currentTailEntry!.Ip,
            _currentTailEntry!.Category);

        // Step 7: store in the per-tab slot and update the UI cache.
        _tabOverrideEntries[_activeTabIndex] = synth;
        // 2026-05-11 (v7.0.11): override now owns the tab's display identity.
        // The sentinel cache (if any) is stale — clear it so the v7.0.11
        // display-layer order (override → cache → exact lookup → literal)
        // resolves cleanly through the override-slot fast path.
        if (_activeTabIndex < _tabSelectedCsvEntries.Count)
        {
            _tabSelectedCsvEntries[_activeTabIndex] = null;
        }
        _currentTailEntry = synth;

        // Step 8: pass primitives to context. !synth.IsSnSerial routes through
        // IsValidSnSerialString — the new validator. Empty composedSerial
        // always routes Penta (RDP); "SN-<digits>" always routes Pacific (SSH).
        ActiveContext.SelectTailWithManualOverride(
            synth.Tail,
            synth.Ip,
            !synth.IsSnSerial);

        // Step 9: tab strip updates. 2026-05-11 (v7.0.7): RefreshTabStrip
        // now reads through ComputeTabDisplayLabel — for non-sentinel synth
        // Tail (the common case after override commit) the helper's fast
        // path returns ctx.Tail directly, so behavior is unchanged here.
        RefreshTabStrip();

        // Step 10: enter Override displayed — boxes stay visible, become read-only.
        ExitToOverrideDisplayed();
    }

    // Called from the same hooks that today drive UpdateIpBoxReadOnly — i.e.
    // state-change events, tab switch, and phase changes. Updates the pencil
    // button's text/icon and Enabled flag, and force-exits Editing if the
    // session lock engages while the user is still mid-edit.
    private void UpdateTailEditButtonState()
    {
        if (_activeTabIndex < 0)
        {
            // Pre-init / no active tab. Default to refresh-enabled.
            tailRefreshButton.Text = "↻";
            tailRefreshButton.Enabled = true;
            return;
        }

        var hasOverride = _activeTabIndex < _tabOverrideEntries.Count
            && _tabOverrideEntries[_activeTabIndex] is not null;
        var hasTail = _currentTailEntry is not null;
        var quickLinksBusy = _quickLinksModule?.IsBusy ?? false;
        var sessionLocked = ActiveContext.IsSelectionLocked;
        var inPencilMode = hasTail || hasOverride;

        // Glyph: refresh when no tail and no override; pencil otherwise.
        tailRefreshButton.Text = inPencilMode ? "✎" : "↻";

        // Enabled rules — single source of truth for tailRefreshButton.Enabled.
        // 2026-05-10 (v7.0.2): both modes gate on IsSelectionLocked + busy.
        // Pencil re-enables on Disconnect (back to Idle), matching IP-edit
        // semantics. Edit commit transitions phase to Idle so the next ping
        // starts fresh; multi-tab dupe-detection still runs in CommitTailEditCore.
        tailRefreshButton.Enabled = !sessionLocked && !quickLinksBusy;

        // Force-exit if the session lock engaged while the user was in Editing.
        // Branch by override-slot null/non-null per spec edge case 7.
        if (_tailEditModeActive && sessionLocked)
        {
            if (hasOverride) ExitToOverrideDisplayed();
            else ExitToNormal();
        }
    }

    // 2026-05-10 (v7.0.6): Returns the digit suffix to show in the SN edit
    // box for a stored serial. Centralizes the "stored serial → display
    // suffix" mapping so every site that writes serialEditBox.Text from a
    // stored serial behaves identically. Without this routing the box would
    // visually duplicate the "SN-" already shown in snPrefixLabel.
    //   "SN-005"      → "005"
    //   "SN-123456"   → "123456"
    //   ""            → ""   (Penta — box is empty, label still shown as hint)
    //   "N/A"         → ""   (Rochester convention; treat as no SN)
    //   "SN-"         → ""   (defensive — should never be stored, but safe)
    //   anything else → ""   (matches the contract; no other stored shapes valid)
    private static string ExtractSerialSuffixForEditing(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return string.Empty;
        var trimmed = serial.Trim();
        if (string.Equals(trimmed, "N/A", System.StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (TailEntry.IsValidSnSerialString(trimmed))
            return trimmed.Substring(3);   // skip "SN-"
        return string.Empty;
    }
}
