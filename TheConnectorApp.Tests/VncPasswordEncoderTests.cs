using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class VncPasswordEncoderTests
{
    [Theory]
    [InlineData("password", "dbd83cfd727a1458")] // VNC DES with bit-reversed fixed key
    [InlineData("", "5ab2cdc0badcaf13")]           // empty password → all-zero plaintext encrypted
    [InlineData("12345678", "f0e43164f6c2e373")] // exactly 8 chars
    [InlineData("123456789", "f0e43164f6c2e373")] // truncated to 8 chars — same as above
    [InlineData("a", "d8d1e367e1d17646")]          // single char, rest zero-padded
    public void Encode_KnownVectors(string plainPassword, string expectedHex)
    {
        var result = VncPasswordEncoder.Encode(plainPassword);

        Assert.Equal(expectedHex, result);
    }

    [Fact]
    public void Encode_AlwaysReturns16HexChars()
    {
        var result = VncPasswordEncoder.Encode("test");

        Assert.Equal(16, result.Length);
        Assert.Matches("^[0-9a-f]{16}$", result);
    }

    [Fact]
    public void Encode_TruncatesAt8Chars()
    {
        var short8 = VncPasswordEncoder.Encode("12345678");
        var long9 = VncPasswordEncoder.Encode("123456789");
        var long20 = VncPasswordEncoder.Encode("12345678extrachars!");

        Assert.Equal(short8, long9);
        Assert.Equal(short8, long20);
    }
}
