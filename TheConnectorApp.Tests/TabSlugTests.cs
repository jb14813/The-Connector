using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class TabSlugTests
{
    [Fact]
    public void For_SameInputs_ReturnsSameSlug()
    {
        var a = TabSlug.For("N123AB", "10.1.2.3");
        var b = TabSlug.For("N123AB", "10.1.2.3");
        Assert.Equal(a, b);
    }

    [Fact]
    public void For_KnownTailAndIp_PreservesStableCrossSessionSlug()
    {
        Assert.Equal("e6f9", TabSlug.For("N123AB", "10.1.2.3"));
    }

    [Fact]
    public void For_DifferentTail_ReturnsDifferentSlug()
    {
        var a = TabSlug.For("N123AB", "10.1.2.3");
        var b = TabSlug.For("N999ZZ", "10.1.2.3");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void For_DifferentIp_ReturnsDifferentSlug()
    {
        var a = TabSlug.For("N123AB", "10.1.2.3");
        var b = TabSlug.For("N123AB", "10.4.5.6");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void For_Slug_IsFourLowercaseHexChars()
    {
        var slug = TabSlug.For("N123AB", "10.1.2.3");
        Assert.Equal(4, slug.Length);
        foreach (var c in slug)
        {
            Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'),
                $"Non-hex character '{c}' in slug '{slug}'");
        }
    }

    [Fact]
    public void For_NullAndEmpty_ReturnPlaceholder()
    {
        Assert.Equal("----", TabSlug.For(null, null));
        Assert.Equal("----", TabSlug.For("", ""));
    }

    [Fact]
    public void For_OnlyTail_StillProducesStableSlug()
    {
        var a = TabSlug.For("N123AB", null);
        var b = TabSlug.For("N123AB", null);
        Assert.Equal(a, b);
        Assert.NotEqual("----", a);
    }
}
