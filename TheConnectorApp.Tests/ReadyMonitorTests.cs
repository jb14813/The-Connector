using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests;

public class ReadyMonitorTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]  // ping succeeded → no restart even when disconnected
    public void ReadyMonitor_RestartsOnlyWhenDisconnected(bool isConnected, bool pingSucceeded, bool expectedRestart)
    {
        var restart = PingModule.ShouldRestartAfterPing(isConnected, pingSucceeded);
        Assert.Equal(expectedRestart, restart);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public void ReadyMonitor_PortCheck_RestartsOnlyWhenDisconnectedAndPortDown(bool isConnected, bool portReady, bool expectedRestart)
    {
        var restart = PingModule.ShouldRestartAfterPort(isConnected, portReady);
        Assert.Equal(expectedRestart, restart);
    }
}
