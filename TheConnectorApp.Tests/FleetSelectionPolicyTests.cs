using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class FleetSelectionPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnassignedDevicesWithDifferentIps_DoNotCollideByNATail(bool fromFleet)
    {
        var source = fromFleet ? SelectionSource.Fleet : SelectionSource.Dropdown;
        var decision = FleetSelectionPolicy.Decide(source, "N/A", 0, 2, -1, false, false, false);
        Assert.Equal(CsvSelectionDecisionKind.Accept, decision.Kind);
    }

    [Fact]
    public void Dropdown_SameRowNoOpWinsBeforeDuplicateTailAndIp()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Dropdown,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: 3,
            sameRowAsCache: true,
            sameTargetIp: false,
            hasManualIpOverride: true);

        Assert.Equal(CsvSelectionDecisionKind.NoOp, decision.Kind);
    }

    [Fact]
    public void Dropdown_DuplicateTailWinsBeforeDuplicateIp()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Dropdown,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: 3,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);

        Assert.Equal(CsvSelectionDecisionKind.SwitchTab, decision.Kind);
        Assert.Equal(2, decision.TabIndex);
    }

    [Fact]
    public void Dropdown_DuplicateIpSwitchesWhenTailIsNotOpen()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Dropdown,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: -1,
            collidingIpTab: 3,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);

        Assert.Equal(CsvSelectionDecisionKind.SwitchTab, decision.Kind);
        Assert.Equal(3, decision.TabIndex);
    }

    [Fact]
    public void Dropdown_NoMatchingTabOrCachedRow_AcceptsSelection()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Dropdown,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: -1,
            collidingIpTab: -1,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);

        Assert.Equal(CsvSelectionDecisionKind.Accept, decision.Kind);
        Assert.Equal(-1, decision.TabIndex);
    }

    [Fact]
    public void Fleet_DuplicateIpWinsBeforeSameRowNoOpAndDuplicateTail()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Fleet,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: 3,
            sameRowAsCache: true,
            sameTargetIp: false,
            hasManualIpOverride: true);

        Assert.Equal(CsvSelectionDecisionKind.SwitchTab, decision.Kind);
        Assert.Equal(3, decision.TabIndex);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Fleet_SameCachedRow_NoOpsForManualOverrideOrSameTarget(
        bool hasManualIpOverride,
        bool sameTargetIp)
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Fleet,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: -1,
            sameRowAsCache: true,
            sameTargetIp,
            hasManualIpOverride);

        Assert.Equal(CsvSelectionDecisionKind.NoOp, decision.Kind);
        Assert.Equal(-1, decision.TabIndex);
    }

    [Fact]
    public void Copy_DuplicateTailNeverSwitches_IpCollisionStillWins()
    {
        var byTail = FleetSelectionPolicy.Decide(
            SelectionSource.Copy,
            selectedTail: "St. George, UT-Copy station",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: -1,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);
        Assert.Equal(CsvSelectionDecisionKind.Accept, byTail.Kind);

        var byIp = FleetSelectionPolicy.Decide(
            SelectionSource.Copy,
            selectedTail: "St. George, UT-Copy station",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: 3,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);
        Assert.Equal(CsvSelectionDecisionKind.SwitchTab, byIp.Kind);
        Assert.Equal(3, byIp.TabIndex);
    }

    [Fact]
    public void Fleet_SentinelDuplicateTailDoesNotSwitchByTailAlone()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Fleet,
            selectedTail: "SN-Orphan",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: -1,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);

        Assert.Equal(CsvSelectionDecisionKind.Accept, decision.Kind);
    }

    [Fact]
    public void Fleet_NormalDuplicateTailStillSwitches()
    {
        var decision = FleetSelectionPolicy.Decide(
            SelectionSource.Fleet,
            selectedTail: "N12345",
            activeTabIndex: 0,
            existingTailTab: 2,
            collidingIpTab: -1,
            sameRowAsCache: false,
            sameTargetIp: false,
            hasManualIpOverride: false);

        Assert.Equal(CsvSelectionDecisionKind.SwitchTab, decision.Kind);
        Assert.Equal(2, decision.TabIndex);
    }
}
