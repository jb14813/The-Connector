using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace TheConnectorApp.Tests
{
    public class TailEntryExtendedTests
    {
        #region GetIndex Tests

        [Fact]
        public void GetIndex_ExistingHeader_ReturnsCorrectIndex()
        {
            var headers = new List<string> { "Tail", "IP", "Serial", "Category" };
            var index = TailEntry.GetIndex(headers, "Serial");
            Assert.Equal(2, index);
        }

        [Fact]
        public void GetIndex_CaseInsensitiveMatch_ReturnsCorrectIndex()
        {
            var headers = new List<string> { "Tail", "IP", "Serial", "Category" };
            var index = TailEntry.GetIndex(headers, "serial");
            Assert.Equal(2, index);
        }

        [Fact]
        public void GetIndex_NonExistingHeader_ReturnsMinusOne()
        {
            var headers = new List<string> { "Tail", "IP", "Serial", "Category" };
            var index = TailEntry.GetIndex(headers, "NonExistent");
            Assert.Equal(-1, index);
        }

        #endregion

        #region GetField Tests

        [Fact]
        public void GetField_ValidIndex_ReturnsValue()
        {
            var fields = new List<string> { "N123", "192.168.1.1", "SN-456", "Router" };
            var result = TailEntry.GetField(fields, 2);
            Assert.Equal("SN-456", result);
        }

        [Fact]
        public void GetField_NegativeIndex_ReturnsEmptyString()
        {
            var fields = new List<string> { "N123", "192.168.1.1", "SN-456", "Router" };
            var result = TailEntry.GetField(fields, -1);
            Assert.Equal("", result);
        }

        [Fact]
        public void GetField_OutOfBoundsIndex_ReturnsEmptyString()
        {
            var fields = new List<string> { "N123", "192.168.1.1", "SN-456", "Router" };
            var result = TailEntry.GetField(fields, 10);
            Assert.Equal("", result);
        }

        [Fact]
        public void GetField_NullFieldValue_ReturnsEmptyString()
        {
            var fields = new List<string> { "N123", null!, "SN-456", "Router" };
            var result = TailEntry.GetField(fields, 1);
            Assert.Equal("", result);
        }

        #endregion

        #region Display Property Tests

        [Fact]
        public void Display_TailWithSerialAndAircard_FormatsCorrectly()
        {
            var entry = new TailEntry("N123", "SN-456", "10.0.0.1", "Air Card Router");
            Assert.Equal("N123 - SN-456 (Aircard)", entry.Display);
        }

        [Fact]
        public void Display_TailWithSerialNoAircard_FormatsCorrectly()
        {
            var entry = new TailEntry("N123", "SN-456", "10.0.0.1", "Router");
            Assert.Equal("N123 - SN-456", entry.Display);
        }

        [Fact]
        public void Display_TailOnlyNoSerial_FormatsCorrectly()
        {
            var entry = new TailEntry("N123", "", "10.0.0.1", "Router");
            Assert.Equal("N123", entry.Display);
        }

        [Fact]
        public void Display_AircardCaseInsensitive_DetectsCorrectly()
        {
            var entry = new TailEntry("N123", "SN-456", "10.0.0.1", "AIR CARD device");
            Assert.Equal("N123 - SN-456 (Aircard)", entry.Display);
        }

        #endregion

        #region LoadFromCsv Edge Cases

        [Fact]
        public void LoadFromCsv_MissingFile_ThrowsWithConfiguredPath()
        {
            var missingPath = Path.Combine(
                Path.GetTempPath(),
                $"tc-tailentry-missing-{Guid.NewGuid():N}.csv");

            Assert.False(File.Exists(missingPath));

            var ex = Assert.Throws<FileNotFoundException>(() => TailEntry.LoadFromCsv(missingPath));

            Assert.Equal(missingPath, ex.FileName);
            Assert.Equal(
                "Could not find aircraft_ip_report.csv in the Reports folder next to the executable.",
                ex.Message.Replace($"{Environment.NewLine}File name: '{missingPath}'", string.Empty));
        }

        [Fact]
        public void LoadFromCsv_ZeroByteFile_ReturnsEmptyList()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                Assert.Equal(0, new FileInfo(tempFile).Length);

                var result = TailEntry.LoadFromCsv(tempFile);

                Assert.Empty(result);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_HeadersOnly_ReturnsEmptyList()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(tempFile, "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory\n");
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Empty(result);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_MissingRequiredColumn_ThrowsInvalidDataException()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(tempFile, "AssociatedSerialNumber,DeviceCategory\nSN-456,Router\n");
                Assert.Throws<InvalidDataException>(() => TailEntry.LoadFromCsv(tempFile));
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Theory]
        [InlineData("N/A")]
        [InlineData("n/a")]
        [InlineData(" N/a ")]
        public void LoadFromCsv_FilterNATail_IsCaseInsensitiveAndWhitespaceTolerant(
            string unavailableTail)
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory\n" +
                         $"{unavailableTail},192.168.1.1,SN-123,Router\n" +
                         "N456,192.168.1.2,SN-789,Router\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Single(result);
                Assert.Equal("N456", result[0].Tail);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_RochesterTail_Admitted()
        {
            // 2026-05-08: Rochester rows are now admitted. The "rochester" filter
            // was removed from TailEntry.LoadFromCsv as part of the manual
            // tail/serial override feature so spare/non-deployed devices in
            // Rochester / Field Storage appear in the dropdown.
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory\n" +
                         "rochester-test,192.168.1.1,SN-123,Router\n" +
                         "N456,192.168.1.2,SN-789,Router\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Equal(2, result.Count);
                Assert.Contains(result, e =>
                    string.Equals(e.Tail, "rochester-test", System.StringComparison.OrdinalIgnoreCase));
                Assert.Contains(result, e => e.Tail == "N456");
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_SnOrphanRows_SortBetweenNormalAndRochester()
        {
            // 2026-05-10 (v7.0.5): "SN-Orphan" tails come from devices with a
            // real serial but no QB-assigned aircraft. They sort below normal
            // aircraft (so the dropdown's top is uncluttered for routine work)
            // but above Rochester / Field Storage rows.
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory\n" +
                         "N100,10.0.0.1,SN-100,Router\n" +
                         "Rochester-Office,10.0.0.2,N/A,Router\n" +
                         "SN-Orphan,10.0.0.3,SN-005,Router\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Equal(3, result.Count);
                Assert.Equal("N100", result[0].Tail);
                Assert.Equal("SN-Orphan", result[1].Tail);
                Assert.Equal("Rochester-Office", result[2].Tail);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_FilterEmptyIP_Excluded()
        {
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory\n" +
                         "N123,,SN-456,Router\n" +
                         "N456,192.168.1.2,SN-789,Router\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Single(result);
                Assert.Equal("N456", result[0].Tail);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_SnSerialsSortFirst()
        {
            // 2026-05-11 (v7.0.7): added AssetID column. Assertions still
            // only check Serial; AssetID values are arbitrary placeholders.
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory,AssetID\n" +
                         "N123,192.168.1.1,,Router,1101\n" +
                         "N456,192.168.1.2,SN-789,Router,1102\n" +
                         "N789,192.168.1.3,,Router,1103\n" +
                         "N012,192.168.1.4,SN-123,Router,1104\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);

                Assert.Equal(4, result.Count);
                // SN-* serials sort first within bucket 0.
                Assert.StartsWith("SN-", result[0].Serial);
                Assert.StartsWith("SN-", result[1].Serial);
                // Penta rows (empty serial) come after.
                Assert.Equal(string.Empty, result[2].Serial);
                Assert.Equal(string.Empty, result[3].Serial);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_PopulatesAssetIdFromColumn()
        {
            // 2026-05-11 (v7.0.7): AssetID column parsed and stored on TailEntry.
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory,AssetID\n" +
                         "N100,10.0.0.1,SN-100,Router,12345\n" +
                         "SN-Orphan,10.0.0.2,SN-005,WiFi Routers,29962\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Equal(2, result.Count);
                Assert.Contains(result, e => e.Tail == "N100" && e.AssetId == "12345");
                Assert.Contains(result, e => e.Tail == "SN-Orphan" && e.AssetId == "29962");
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_RochesterRows_GroupNonAircardsFirstThenAircards()
        {
            // 2026-05-11 (v7.0.9): Within the Rochester sentinel bucket, rows
            // group with non-Aircard categories first (alphabetical), then
            // Air Cards at the bottom. AssetID tie-breaks within each tier.
            // Pre-v7.0.8 all 45 production Rochester rows tied on every sort
            // key (same Tail, same Serial 'N/A') and appeared in CSV input
            // order. v7.0.8 grouped by Category alphabetically (Aircards
            // first); v7.0.9 demotes Aircards to the bottom per user
            // preference (routers are used more often).
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,AssociatedSerialNumber,IPAddress,DeviceCategory,AssetID\n" +
                         "Rochester-Office,N/A,10.0.0.1,WiFi Routers,40000\n" +
                         "Rochester-Office,N/A,10.0.0.2,Air Cards,585-405-2700\n" +
                         "Rochester-Office,N/A,10.0.0.3,WiFi Routers,31800\n" +
                         "Rochester-Office,N/A,10.0.0.4,Air Cards,585-405-2523\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Equal(4, result.Count);
                // WiFi Routers first (non-Aircard tier), by AssetID.
                Assert.Equal("WiFi Routers", result[0].Category);
                Assert.Equal("31800", result[0].AssetId);
                Assert.Equal("WiFi Routers", result[1].Category);
                Assert.Equal("40000", result[1].AssetId);
                // Then Air Cards at the bottom, by AssetID.
                Assert.Equal("Air Cards", result[2].Category);
                Assert.Equal("585-405-2523", result[2].AssetId);
                Assert.Equal("Air Cards", result[3].Category);
                Assert.Equal("585-405-2700", result[3].AssetId);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LoadFromCsv_MissingAssetIdColumn_DefaultsToEmptyString()
        {
            // Test CSV without an AssetID column — parser must not throw, and
            // AssetId on each row must default to empty string.
            var tempFile = Path.GetTempFileName();
            try
            {
                var csv = "AssociatedTailNumber,IPAddress,AssociatedSerialNumber,DeviceCategory\n" +
                         "N100,10.0.0.1,SN-100,Router\n";
                File.WriteAllText(tempFile, csv);
                var result = TailEntry.LoadFromCsv(tempFile);
                Assert.Single(result);
                Assert.Equal(string.Empty, result[0].AssetId);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        #endregion
    }
}
