using System.IO;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class TailEntryTests
{
    [Theory]
    [InlineData("", "In-Transit")]
    [InlineData("N/A", "In-Transit")]
    [InlineData(" n/a ", "Reserved")]
    [InlineData("N/A", "Missing")]
    public void LoadFromCsv_UnassignedDeviceWithAssetId_RemainsVisible(string tail, string status)
    {
        var temp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(temp,
                "AssociatedTailNumber,AssociatedSerialNumber,IPAddress,DeviceCategory,AssetID,DeviceStatus\n" +
                $"{tail},N/A,192.0.2.10,WiFi Routers,24835,{status}\n");

            var entry = Assert.Single(TailEntry.LoadFromCsv(temp));
            Assert.Equal("N/A", entry.Tail);
            Assert.StartsWith("24835", entry.Display);
            Assert.Equal(("24835", true), Form1.ResolveAssetPandaSearch(entry));
        }
        finally { File.Delete(temp); }
    }

    [Fact]
    public void LoadFromCsv_ReservationAndShippingTails_AreAdditionalDeviceDetails()
    {
        var temp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(temp,
                "AssociatedTailNumber,IPAddress,AssetID,DeviceStatus,ReservationPlane,ShipDestination\n" +
                "N/A,192.0.2.10,24835,In-Transit,N97413,N54015\n" +
                "ROCHESTER-OFFICE,192.0.2.11,24802,Reserved,N80118,\n" +
                "N123AB,192.0.2.12,24803,Installed (Plane),N888GT,\n");

            var entries = TailEntry.LoadFromCsv(temp);
            Assert.Equal(3, entries.Count);
            var transit = Assert.Single(entries, e => e.AssetId == "24835");
            Assert.Equal("N/A", transit.Tail);
            Assert.Contains("24835", transit.Display);
            Assert.Contains("In-Transit", transit.Display);
            Assert.Contains("Ship to: N54015", transit.Display);
            Assert.Contains("Reserved: N97413", transit.Display);
            var reserved = Assert.Single(entries, e => e.AssetId == "24802");
            Assert.Contains("24802", reserved.Display);
            Assert.Contains("Reserved: N80118", reserved.Display);
            Assert.Equal("N123AB", Assert.Single(entries, e => e.AssetId == "24803").Tail);
        }
        finally { File.Delete(temp); }
    }

    [Fact]
    public void LoadFromCsv_ShippingLocationThatIsNotATail_IsNotAnAircraftLabel()
    {
        var temp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(temp,
                "AssociatedTailNumber,IPAddress,AssetID,Ship Destination (Location)\n" +
                "N/A,192.0.2.10,24835,Rochester Office\n" +
                "N/A,192.0.2.11,24836, n54015 \n");

            var entries = TailEntry.LoadFromCsv(temp);
            Assert.Equal("24835", Assert.Single(entries, e => e.AssetId == "24835").Display);
            Assert.Contains("Ship to: N54015", Assert.Single(entries, e => e.AssetId == "24836").Display);
        }
        finally { File.Delete(temp); }
    }

    [Fact]
    public void LoadFromCsv_FiltersAndOrdersExpectedEntries()
    {
        // 2026-05-11 (v7.0.7): added AssetID column at the end. Existing
        // assertions are on Tail/Serial; AssetID values are arbitrary and
        // don't change the bucket-sort assertions.
        var csv = "AssociatedTailNumber,AssociatedSerialNumber,IPAddress,DeviceCategory,Program,AssetID\n" +
                  "SN-TAIL,SN-123,10.0.0.1,air card,Alpha,1001\n" +
                  "PENTA-TAIL,,10.0.0.2,WiFi Routers,penta,1002\n" +
                  "N/A,,10.0.0.3,,,1003\n" +
                  "SN-Orphan,SN-005,10.0.0.5,WiFi Routers,pacific,29962\n" +
                  "Rochester-Office,N/A,10.0.0.4,,,31800\n" +
                  "TAIL3,SN-999,,,,1006\n";

        var temp = Path.GetTempFileName();
        File.WriteAllText(temp, csv);

        try
        {
            var entries = TailEntry.LoadFromCsv(temp);
            Assert.Equal(5, entries.Count);
            // Bucket 0: normal aircraft. SN-* serial first, then non-SN.
            Assert.Equal("SN-TAIL", entries[0].Tail);
            Assert.Equal("SN-123", entries[0].Serial);
            Assert.Equal("PENTA-TAIL", entries[1].Tail);
            Assert.Equal(string.Empty, entries[1].Serial);
            // Bucket 1: SN-Orphan above Rochester.
            Assert.Equal("SN-Orphan", entries[2].Tail);
            Assert.Equal("SN-005", entries[2].Serial);
            // Bucket 2: unassigned devices use their AssetID, then Rochester.
            Assert.Equal("N/A", entries[3].Tail);
            Assert.Equal("1003", entries[3].Display);
            Assert.Equal("Rochester-Office", entries[4].Tail);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public void Display_NaSerial_TreatedAsBlank()
    {
        // 2026-05-10 (v7.0.5): Rochester rows literally carry "N/A" in the SN
        // column and the dropdown should not show "Rochester-Office - N/A".
        var entry = new TailEntry("Rochester-Office", "N/A", "10.0.0.4", string.Empty);
        Assert.Equal("Rochester-Office", entry.Display);
    }

    [Fact]
    public void Display_BlankSerial_NoDash()
    {
        var entry = new TailEntry("TAIL", string.Empty, "10.0.0.1", string.Empty);
        Assert.Equal("TAIL", entry.Display);
    }

    [Fact]
    public void Display_AircardCategory_AppendsAircardLabel()
    {
        var entry = new TailEntry("TAIL", "SN-001", "10.0.0.1", "air card");
        Assert.Equal("TAIL - SN-001 (Aircard)", entry.Display);
    }

    [Theory]
    [InlineData("SN-1", true)]
    [InlineData("SN-005", true)]
    [InlineData("SN-123456", true)]
    [InlineData("sn-005", true)]            // case-insensitive prefix
    [InlineData("Sn-007", true)]
    public void IsValidSnSerialString_RecognizesValidPacificSerials(string s, bool expected) =>
        Assert.Equal(expected, TailEntry.IsValidSnSerialString(s));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("N/A")]
    [InlineData("SN-")]                     // prefix only — the v7.0.5 hole
    [InlineData("SN-abc")]
    [InlineData("SN-005a")]                 // digits with trailing letter
    [InlineData("ABC123")]
    [InlineData("SN- 005")]                 // space after dash
    public void IsValidSnSerialString_RejectsEverythingElse(string s) =>
        Assert.False(TailEntry.IsValidSnSerialString(s));

    [Fact]
    public void Display_SnOrphanWithAssetId_UsesAssetIdInTailPosition()
    {
        var entry = new TailEntry("SN-Orphan", "SN-005", "10.0.0.1", "WiFi Routers", assetId: "29962");
        Assert.Equal("29962 - SN-005", entry.Display);
    }

    [Fact]
    public void Display_RochesterWithAssetId_UsesAssetIdAlone()
    {
        // Rochester serial is "N/A" → v7.0.5 N/A-as-blank rule → no serial part.
        var entry = new TailEntry("Rochester-Office", "N/A", "10.0.0.2", string.Empty, assetId: "31800");
        Assert.Equal("31800", entry.Display);
    }

    [Fact]
    public void Display_RochesterAircardWithAssetId_KeepsAircardSuffix()
    {
        // Live CSV has Rochester Air Card rows (cat=Air Cards) — AssetID
        // substitution is independent of the Aircard category check.
        var entry = new TailEntry("ROCHESTER-OFFICE", "N/A", "10.0.0.3", "Air Cards", assetId: "585-405-2523");
        Assert.Equal("585-405-2523 (Aircard)", entry.Display);
    }

    [Fact]
    public void Display_NormalAircraftAssetIdIgnored()
    {
        // Normal aircraft tail does not trigger the alias even if AssetId is set.
        var entry = new TailEntry("N12345", "SN-005", "10.0.0.4", string.Empty, assetId: "29999");
        Assert.Equal("N12345 - SN-005", entry.Display);
    }

    [Fact]
    public void Display_SentinelWithEmptyAssetId_FallsBackToTail()
    {
        // Test CSV missing the AssetID column → defensive fallback to literal tail.
        var entry = new TailEntry("SN-Orphan", "SN-001", "10.0.0.5", string.Empty);
        Assert.Equal("SN-Orphan - SN-001", entry.Display);
    }

    [Theory]
    [InlineData("SN-Orphan", true)]
    [InlineData("sn-orphan", true)]
    [InlineData("SN-OrphanFoo", true)]               // StartsWith — defensive
    [InlineData("Rochester-Office", true)]
    [InlineData("rochester-test", true)]
    [InlineData("ROCHESTER-OFFICE", true)]
    [InlineData("N12345", false)]
    [InlineData("SN-Tail", false)]                    // not "SN-Orphan*"
    [InlineData("", false)]
    public void TailIsSentinel_RecognizesNonInformativeTails(string tail, bool expected) =>
        Assert.Equal(expected, TailEntry.TailIsSentinel(tail));
}
