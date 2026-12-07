namespace TheConnectorApp;

public partial class Form1
{
    private bool TrySelectCsvTailEntry(TailEntry selected, SelectionSource source)
    {
        var previousEntry = _currentTailEntry;
        var cachedRow = _activeTabIndex >= 0
            && _activeTabIndex < _tabSelectedCsvEntries.Count
            ? _tabSelectedCsvEntries[_activeTabIndex] : null;
        var sameRowAsCache = cachedRow != null
            && string.Equals(selected.Tail, cachedRow.Tail, StringComparison.OrdinalIgnoreCase)
            && string.Equals(selected.Ip, cachedRow.Ip, StringComparison.OrdinalIgnoreCase);
        var sameTargetIp = string.Equals(selected.Ip, ActiveContext.TargetIp, StringComparison.OrdinalIgnoreCase);

        int existingTailTab = FindTabByTail(selected.Tail);
        int collidingIpTab = FindTabByTargetIp(selected.Ip);
        var decision = FleetSelectionPolicy.Decide(
            source,
            selected.Tail,
            _activeTabIndex,
            existingTailTab,
            collidingIpTab,
            sameRowAsCache,
            sameTargetIp,
            ActiveContext.HasManualIpOverride);

        if (decision.Kind == CsvSelectionDecisionKind.SwitchTab)
        {
            SwitchTab(decision.TabIndex);
            return true;
        }

        if (decision.Kind == CsvSelectionDecisionKind.NoOp)
        {
            if (source == SelectionSource.Dropdown
                && previousEntry is not null
                && !ReferenceEquals(tailDropdown.SelectedItem, previousEntry))
            {
                _suppressTailSelectionChanged = true;
                try { tailDropdown.SelectedItem = previousEntry; }
                finally { _suppressTailSelectionChanged = false; }
            }
            return true;
        }

        _currentTailEntry = selected;
        // 2026-09-09 (v7.9.2): an aircraft row replaces any Copy selection. The
        // Copy source itself set the gate before calling in (v7.9.4), so leave it.
        if (source != SelectionSource.Copy)
        {
            SetActiveTabSelectionKind(TabSelectionKind.Aircraft);
        }
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabSelectedCsvEntries.Count)
        {
            _tabSelectedCsvEntries[_activeTabIndex] = selected;
        }

        statusLabel.Text = string.Empty;
        StopWorkingAnimation();
        _dotIndex = 0;
        bool isWindowsTail = !selected.IsSnSerial;
        ActiveContext.SelectTail(selected.Tail, selected.Ip, isWindowsTail);
        _currentTargetIp = ActiveContext.TargetIp;
        ipBox.Text = _currentTargetIp ?? selected.Ip;
        SyncDropdownForAcceptedCsvEntry(selected, source);
        pingTimeLabel.Text = string.Empty;
        if (_currentTargetIp is not null)
        {
            SetActionState(ActionState.Ping);
            actionButton.Enabled = true;
        }
        else
        {
            statusLabel.Text = "Invalid IP address";
            statusLabel.ForeColor = Color.DarkRed;
        }

        UpdateQuickLinkButtons(_currentTailEntry is not null);
        UpdateSessionButtons();
        RefreshTabStrip();
        return true;
    }

    private void SyncDropdownForAcceptedCsvEntry(TailEntry selected, SelectionSource source)
    {
        // Dropdown-originated selections already own the dropdown state; Fleet
        // and Copy (v7.9.4) selections must rebuild it to show the chosen row.
        if (source == SelectionSource.Dropdown)
        {
            return;
        }

        if (!string.IsNullOrEmpty(searchBox.Text))
        {
            _suppressSearchChanged = true;
            try { searchBox.Text = string.Empty; }
            finally { _suppressSearchChanged = false; }
        }

        RefreshTailDropdown(string.Empty, isUserFiltering: false, forceWhenLocked: true, updateButtons: false);

        if (tailDropdown.DataSource is not List<TailEntry> list)
        {
            return;
        }

        int selectedIndex = list.FindIndex(e =>
            string.Equals(e.Tail, selected.Tail, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Ip, selected.Ip, StringComparison.OrdinalIgnoreCase));

        if (selectedIndex < 0 || tailDropdown.SelectedIndex == selectedIndex)
        {
            return;
        }

        _suppressTailSelectionChanged = true;
        try { tailDropdown.SelectedIndex = selectedIndex; }
        finally { _suppressTailSelectionChanged = false; }

        _currentTailEntry = ResolveActiveEntry(tailDropdown.SelectedItem as TailEntry);
    }
}
