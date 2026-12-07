using System;
using System.Globalization;
using System.Text;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public sealed class TerminalDisplayIdentityTests
{
    private static string Encode(string? tail, string? ip) => TerminalDisplayIdentity.Encode(tail, ip);

    private static string Decode(string encoded)
    {
        Assert.InRange(encoded.Length, 4, 620);
        Assert.Equal(0, encoded.Length % 4);
        Assert.Matches("^[0-9A-F]+$", encoded);
        var text = new StringBuilder();
        for (var i = 0; i < encoded.Length; i += 4)
            text.Append((char)ushort.Parse(encoded.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return text.ToString();
    }

    [Theory]
    [InlineData("N123", "10.1.2.3", "Shell — N123 (10.1.2.3)")]
    [InlineData(null, " \t\0", "Shell — unknown (unknown)")]
    [InlineData("  A\t B\n\u202EC  ", "1\u200B2", "Shell — A B C (1 2)")]
    [InlineData("quote\"slash\\😀", "ip", "Shell — quote\"slash\\😀 (ip)")]
    public void ImmutableCaptionSanitizesAndEncodesExactly(string? tail, string? ip, string expected) =>
        Assert.Equal(expected, Decode(Encode(tail, ip)));

    [Fact]
    public void UnpairedSurrogatesAreReplacedOncePerInvalidUnit()
    {
        // Attribute string metadata does not preserve ill-formed UTF-16.
        var malformed = new string(new[] { 'a', (char)0xd800, 'b', (char)0xdc00, 'c' });
        Assert.Equal("Shell — a\uFFFDb\uFFFDc (ip)", Decode(Encode(malformed, "ip")));
    }

    [Fact]
    public void EveryForbiddenDisplayCharacterIsReplacedWithoutChangingInputs()
    {
        foreach (var scalar in new[] { 0, 31, 127, 159, 0x61c, 0x200b, 0x200f, 0x2028, 0x202e, 0x2060, 0x2066, 0x2069, 0xfeff })
        {
            var input = "A" + (char)scalar + "B";
            Assert.Equal("Shell — A B (ip)", Decode(Encode(input, "ip")));
            Assert.Equal((char)scalar, input[1]);
        }
    }

    [Fact]
    public void BothComponentsAreIndependentlyBoundedWithoutSplittingSurrogatePairs()
    {
        var caption = Decode(Encode(new string('t', 78) + "😀rest", new string('i', 62) + "😀rest"));
        Assert.Equal("Shell — " + new string('t', 78) + "… (" + new string('i', 62) + "…)", caption);
        Assert.Equal(155, Decode(Encode(new string('t', 80), new string('i', 64))).Length);
        Assert.Equal(620, Encode(new string('t', 80), new string('i', 64)).Length);
    }
}
