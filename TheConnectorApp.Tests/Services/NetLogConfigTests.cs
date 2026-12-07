using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class NetLogConfigTests
{
    [Theory]
    [InlineData(null, NetLogLevel.Info)]
    [InlineData("", NetLogLevel.Info)]
    [InlineData("debug", NetLogLevel.Info)]
    [InlineData("INFO", NetLogLevel.Info)]
    [InlineData(" warn ", NetLogLevel.Warn)]
    [InlineData("WARNING", NetLogLevel.Warn)]
    [InlineData("error", NetLogLevel.Error)]
    public void ParseLevel_NormalizesConfiguredValueOrFallsBackToInfo(
        string? configured,
        object expected)
    {
        Assert.Equal((NetLogLevel)expected, NetLog.ParseLevel(configured));
    }

    [Fact]
    public void MaxSizeBytesFromMegabytes_LargeValueDoesNotOverflow()
    {
        var bytes = NetLog.MaxSizeBytesFromMegabytes(int.MaxValue);

        Assert.Equal(2_251_799_812_636_672L, bytes);
    }
}
