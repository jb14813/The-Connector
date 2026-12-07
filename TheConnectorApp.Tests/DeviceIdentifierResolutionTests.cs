using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class DeviceIdentifierResolutionTests
{
    // ResolveSearchIdentifier is a pure internal static — referencing Form1 to
    // call it does not construct the form, so no STA / message loop is needed.
    [Theory]
    [InlineData("N12345", "SN-005", "SN-005")]                   // SN device → serial wins
    [InlineData("N12345", " SN-005 ", "SN-005")]                  // whitespace serial → trimmed
    [InlineData("N12345", "", "N12345")]                          // aircraft, no serial → tail
    [InlineData("N12345", "N/A", "N12345")]                       // non-SN serial → tail
    [InlineData("SN-Orphan", "SN-123", "SN-123")]                 // orphan w/ real SN → serial
    [InlineData("Rochester-Office", "N/A", "Rochester-Office")]   // sentinel, no SN → tail
    public void ResolveSearchIdentifier_PrefersSnSerialElseTail(
        string tail, string serial, string expected)
    {
        var entry = new TailEntry(tail, serial, "10.0.0.1", string.Empty, string.Empty);

        var result = Form1.ResolveSearchIdentifier(entry);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("ROCHESTER-OFFICE", "N/A", "31800", true)]    // no-SN sentinel w/ AssetID
    [InlineData("SN-Orphan", "SN-005", "29962", false)]       // SN-Orphan: real serial, excluded
    [InlineData("SN-Orphan", "N/A", "29962", false)]          // bad-data SN-Orphan: hard-excluded
    [InlineData("N12345", "SN-005", "12345", false)]          // normal aircraft
    [InlineData("ROCHESTER-OFFICE", "N/A", "", false)]        // sentinel, no AssetID → not classified
    [InlineData("ROCHESTER-OFFICE", "N/A", "   ", false)]     // whitespace AssetID → not classified
    public void IsAssetIdOnlyDevice_ClassifiesNoSnSentinels(
        string tail, string serial, string assetId, bool expected)
    {
        var e = new TailEntry(tail, serial, "10.0.0.1", string.Empty, assetId);

        Assert.Equal(expected, Form1.IsAssetIdOnlyDevice(e));
    }

    [Theory]
    [InlineData("ROCHESTER-OFFICE", "N/A", "31800", "31800", true)]   // AssetID-only → (AssetID, asset_items)
    [InlineData("N12345", "SN-005", "", "SN-005", false)]             // SN device → (serial, no flag)
    [InlineData("SN-Orphan", "SN-005", "29962", "SN-005", false)]     // SN-Orphan → (serial, no flag)
    [InlineData("N12345", "", "", "N12345", false)]                   // normal, no serial → (tail, no flag)
    public void ResolveAssetPandaSearch_PicksValueAndPage(
        string tail, string serial, string assetId, string expectedValue, bool expectedAssetItems)
    {
        var e = new TailEntry(tail, serial, "10.0.0.1", string.Empty, assetId);

        var (value, assetItems) = Form1.ResolveAssetPandaSearch(e);

        Assert.Equal(expectedValue, value);
        Assert.Equal(expectedAssetItems, assetItems);
    }
}
