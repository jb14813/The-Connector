using TheConnectorApp.Services;

namespace TheConnectorApp;

public partial class Form1
{
    private void OnFleetSelectionRequested(TailEntry entry) => ApplyFleetSelectionEntry(entry);

    internal bool ApplyFleetSelectionEntry(TailEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!_allEntries.Any(candidate => ReferenceEquals(candidate, entry)))
        {
            statusLabel.Text = "Fleet selection not found";
            statusLabel.ForeColor = Color.DarkRed;
            AssistantLogger.Warn("Fleet selection rejected because its inventory row is stale.");
            return false;
        }

        int collidingTab = FindTabByTargetIp(entry.Ip);
        if (collidingTab >= 0)
        {
            SwitchTab(collidingTab);
            return true;
        }

        if (ActiveContext.IsSelectionLocked)
        {
            if (_activeTabIndex >= 0
                && _activeTabIndex < _tabSelectedCsvEntries.Count
                && _tabSelectedCsvEntries[_activeTabIndex] is { } cached
                && string.Equals(cached.Tail, entry.Tail, StringComparison.OrdinalIgnoreCase)
                && string.Equals(cached.Ip, entry.Ip, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            statusLabel.Text = "Fleet selection ignored because the active tab is busy.";
            statusLabel.ForeColor = Color.DarkOrange;
            AssistantLogger.Warn("Fleet selection ignored because the active tab is locked.");
            return false;
        }

        return TrySelectCsvTailEntry(entry, SelectionSource.Fleet);
    }
}
