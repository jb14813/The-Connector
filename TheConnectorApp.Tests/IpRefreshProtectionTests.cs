using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class IpRefreshProtectionTests
{
    // Protected phases — IP overrides + recovery state must survive while a tab is here.
    [Fact] public void Pinging_IsProtected() => Assert.True(IpRefreshProtection.IsProtected(ConnectionPhase.Pinging));
    [Fact] public void Connecting_IsProtected() => Assert.True(IpRefreshProtection.IsProtected(ConnectionPhase.Connecting));
    [Fact] public void Connected_IsProtected() => Assert.True(IpRefreshProtection.IsProtected(ConnectionPhase.Connected));
    [Fact] public void Recovering_IsProtected() => Assert.True(IpRefreshProtection.IsProtected(ConnectionPhase.Recovering));

    // Unprotected phases — Ready intentionally NOT protected; SelectTail will reset Ready cleanly.
    [Fact] public void Idle_IsNotProtected() => Assert.False(IpRefreshProtection.IsProtected(ConnectionPhase.Idle));
    [Fact] public void Ready_IsNotProtected() => Assert.False(IpRefreshProtection.IsProtected(ConnectionPhase.Ready));
    [Fact] public void Disconnected_IsNotProtected() => Assert.False(IpRefreshProtection.IsProtected(ConnectionPhase.Disconnected));
}
