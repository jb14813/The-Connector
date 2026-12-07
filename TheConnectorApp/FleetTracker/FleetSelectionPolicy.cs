namespace TheConnectorApp;

internal enum CsvSelectionDecisionKind
{
    Accept,
    NoOp,
    SwitchTab
}

internal readonly record struct CsvSelectionDecision(CsvSelectionDecisionKind Kind, int TabIndex = -1)
{
    public static CsvSelectionDecision Accept() => new(CsvSelectionDecisionKind.Accept);
    public static CsvSelectionDecision NoOp() => new(CsvSelectionDecisionKind.NoOp);
    public static CsvSelectionDecision SwitchTab(int tabIndex) => new(CsvSelectionDecisionKind.SwitchTab, tabIndex);
}

internal static class FleetSelectionPolicy
{
    public static CsvSelectionDecision Decide(
        SelectionSource source,
        string selectedTail,
        int activeTabIndex,
        int existingTailTab,
        int collidingIpTab,
        bool sameRowAsCache,
        bool sameTargetIp,
        bool hasManualIpOverride)
    {
        if (source == SelectionSource.Dropdown)
        {
            // same-row/manual-IP no-op -> duplicate real tail -> duplicate IP -> accept.
            // Sentinel tails identify multiple devices and must not collide by tail alone.
            if (sameRowAsCache && (hasManualIpOverride || sameTargetIp))
            {
                return CsvSelectionDecision.NoOp();
            }

            if (!TailEntry.TailIsSentinel(selectedTail) && existingTailTab >= 0 && existingTailTab != activeTabIndex)
            {
                return CsvSelectionDecision.SwitchTab(existingTailTab);
            }

            if (collidingIpTab >= 0)
            {
                return CsvSelectionDecision.SwitchTab(collidingIpTab);
            }

            return CsvSelectionDecision.Accept();
        }

        // Fleet is a separate user-selection surface. IP already open wins first; sentinel raw tails
        // do not collide by tail alone because they represent multiple inventory rows.
        if (collidingIpTab >= 0)
        {
            return CsvSelectionDecision.SwitchTab(collidingIpTab);
        }

        if (sameRowAsCache && (hasManualIpOverride || sameTargetIp))
        {
            return CsvSelectionDecision.NoOp();
        }

        // v7.9.4: Copy rows collide by IP only. Two copy stations at one
        // location render the same tail text and must open as distinct tabs.
        if (source == SelectionSource.Copy)
        {
            return CsvSelectionDecision.Accept();
        }

        var sentinelFleetSelection = TailEntry.TailIsSentinel(selectedTail);
        if (!sentinelFleetSelection && existingTailTab >= 0 && existingTailTab != activeTabIndex)
        {
            return CsvSelectionDecision.SwitchTab(existingTailTab);
        }

        return CsvSelectionDecision.Accept();
    }
}
