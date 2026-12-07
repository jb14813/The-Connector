// TheConnectorApp.Tests/TunnelKindSpecTests.cs
using System.Linq;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class TunnelKindSpecTests
{
    [Fact]
    public void All_ContainsFiveKinds()
    {
        var specs = TunnelKindSpec.All;
        Assert.Equal(5, specs.Count);
        Assert.Contains(specs, s => s.Kind == TunnelKind.Vnc);
        Assert.Contains(specs, s => s.Kind == TunnelKind.Sfcs);
        Assert.Contains(specs, s => s.Kind == TunnelKind.Http8080);
        Assert.Contains(specs, s => s.Kind == TunnelKind.CcsSftp);
        Assert.Contains(specs, s => s.Kind == TunnelKind.CcsFtp);
    }

    [Fact]
    public void All_FourAreFixedTcp()
    {
        var fixedTcp = TunnelKindSpec.All.Where(s => s.Type == EndpointType.FixedTcp).ToList();
        Assert.Equal(4, fixedTcp.Count);
    }

    [Fact]
    public void All_CcsFtpIsFtpAlg()
    {
        var ccsFtp = TunnelKindSpec.All.Single(s => s.Kind == TunnelKind.CcsFtp);
        Assert.Equal(EndpointType.FtpAlg, ccsFtp.Type);
    }

    [Theory]
    [InlineData(0, "127.0.0.1", 5901u)] // Vnc
    [InlineData(1, "127.0.0.1", 80u)]   // Sfcs
    [InlineData(2, "127.0.0.1", 8080u)] // Http8080
    [InlineData(3, "10.0.0.11", 22u)]   // CcsSftp
    [InlineData(4, "10.0.0.11", 21u)]   // CcsFtp
    public void All_CorrectRemoteEndpoints(int kindInt, string expectedHost, uint expectedPort)
    {
        var kind = (TunnelKind)kindInt;
        var spec = TunnelKindSpec.All.First(s => s.Kind == kind);
        Assert.Equal(expectedHost, spec.RemoteHost);
        Assert.Equal(expectedPort, spec.RemotePort);
    }

}
