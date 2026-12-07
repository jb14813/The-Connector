using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class NetworkConstantsTests
{
    [Fact]
    public void CcsHost_IsExpectedValue()
    {
        Assert.Equal("192.0.2.1", NetworkConstants.CcsHost);
    }

}
