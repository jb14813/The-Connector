using System.Text;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class IpcPipeHostLoggingTests
{
    [Fact]
    public void FormatWireOutDroppedLog_OmitsPayloadWhenPayloadLoggingDisabled()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"msg":"connect","password":"secret"}""");

        var message = IpcPipeHost.FormatWireOutDroppedLog(bytes, includePayload: false);

        Assert.Contains($"{bytes.Length}B", message);
        Assert.DoesNotContain("secret", message);
        Assert.DoesNotContain("password", message);
    }

    [Fact]
    public void FormatWireOutDroppedLog_IncludesPayloadWhenPayloadLoggingEnabled()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"msg":"connect","password":"secret"}""");

        var message = IpcPipeHost.FormatWireOutDroppedLog(bytes, includePayload: true);

        Assert.Contains("secret", message);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("yes", true)]
    public void IsWireFramePayloadLoggingEnabled_ParsesExpectedValues(string? value, bool expected)
    {
        Assert.Equal(expected, IpcPipeHost.IsWireFramePayloadLoggingEnabled(value));
    }
}
