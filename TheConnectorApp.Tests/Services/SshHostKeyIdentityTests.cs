using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class SshHostKeyIdentityTests
{
    [Fact]
    public void ForEndpoint_DefaultPort_UsesBareHost()
    {
        var id = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");

        Assert.Equal("10.1.2.3", id.KnownHostName);
        Assert.Equal("10.1.2.3", id.NetworkHost);
        Assert.Equal(22, id.NetworkPort);
        Assert.Equal("SN-123", id.DisplayName);
    }

    [Fact]
    public void ForEndpoint_NonDefaultPort_UsesBracketedHostPort()
    {
        var id = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 2222, "SN-123");

        Assert.Equal("[10.1.2.3]:2222", id.KnownHostName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ForEndpoint_BlankDisplayName_UsesHost(string? displayName)
    {
        var id = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, displayName);

        Assert.Equal("10.1.2.3", id.DisplayName);
    }

    [Fact]
    public void ForCcsAlias_UsesStableAliasInsteadOfLoopbackPort()
    {
        var id = SshHostKeyIdentity.ForCcsTunnel("127.0.0.1", 49152, "abc123", "SN-123");

        Assert.Equal("127.0.0.1", id.NetworkHost);
        Assert.Equal(49152, id.NetworkPort);
        Assert.Equal("theconnector-ccs-abc123", id.KnownHostName);
        Assert.Equal("SN-123 CCS", id.DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ForCcsAlias_BlankSlug_UsesUnknownAlias(string? tabSlug)
    {
        var id = SshHostKeyIdentity.ForCcsTunnel("127.0.0.1", 49152, tabSlug, "SN-123");

        Assert.Equal("theconnector-ccs-unknown", id.KnownHostName);
        Assert.Equal("SN-123 CCS", id.DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ForCcsAlias_BlankTail_UsesCcsDisplay(string? tail)
    {
        var id = SshHostKeyIdentity.ForCcsTunnel("127.0.0.1", 49152, "abc123", tail);

        Assert.Equal("theconnector-ccs-abc123", id.KnownHostName);
        Assert.Equal("CCS", id.DisplayName);
    }
}
