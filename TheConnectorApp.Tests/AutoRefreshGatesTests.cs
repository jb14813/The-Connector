using Xunit;
using TheConnectorApp;

namespace TheConnectorApp.Tests;

// NOTE: TailReloadMode/ConnectionPhase are internal — a public [Theory] method
// cannot take them as parameters (CS0051: InternalsVisibleTo grants visibility,
// not accessibility widening). House pattern (AppCoordinatorTests): pass ints,
// cast in the body. (int)Enum.Member in InlineData is a legal constant.
public class AutoRefreshGatesTests
{
    // C2: only AutoRefresh forces the dropdown rebuild past IsSelectionLocked.
    [Theory]
    [InlineData((int)TailReloadMode.StartupPopulate, false)]
    [InlineData((int)TailReloadMode.ManualActiveTabApply, false)]
    [InlineData((int)TailReloadMode.AutoRefresh, true)]
    public void ForceDropdownRebuild_OnlyForAutoRefresh(int modeRaw, bool expected)
        => Assert.Equal(expected, AutoRefreshGates.ForceDropdownRebuild((TailReloadMode)modeRaw));

    // Gate 2: Manual always; AutoRefresh only when the active tab is unprotected.
    [Theory]
    [InlineData((int)TailReloadMode.ManualActiveTabApply, (int)ConnectionPhase.Idle, true)]
    [InlineData((int)TailReloadMode.ManualActiveTabApply, (int)ConnectionPhase.Connected, true)] // call sites pre-gate via CanRefreshCsv
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Idle, true)]
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Ready, true)]
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Disconnected, true)]
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Pinging, false)]
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Connecting, false)]
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Connected, false)]
    [InlineData((int)TailReloadMode.AutoRefresh, (int)ConnectionPhase.Recovering, false)]
    [InlineData((int)TailReloadMode.StartupPopulate, (int)ConnectionPhase.Idle, false)]
    public void RunActiveTabReResolution_Matrix(int modeRaw, int phaseRaw, bool expected)
        => Assert.Equal(expected,
            AutoRefreshGates.RunActiveTabReResolution((TailReloadMode)modeRaw, (ConnectionPhase)phaseRaw));

    // M3: a silent poll must never steal focus via the collision SwitchTab.
    [Theory]
    [InlineData((int)TailReloadMode.ManualActiveTabApply, true)]
    [InlineData((int)TailReloadMode.AutoRefresh, false)]
    [InlineData((int)TailReloadMode.StartupPopulate, false)]
    public void AllowCollisionSwitchTab_OnlyManual(int modeRaw, bool expected)
        => Assert.Equal(expected, AutoRefreshGates.AllowCollisionSwitchTab((TailReloadMode)modeRaw));
}
