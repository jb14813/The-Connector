using System;
using System.IO;
using System.Linq;
using TheConnectorApp.CopyStations;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class CopyStationCsvParserTests : IDisposable
{
    private const string Header = "Location Code,Location,Device Type,Device Name,IP Address,Remote Access";
    private const string NineRows =
        Header + "\n" +
        "SGU,\"St. George, UT\",Windows workstation,sgu-imgwork01,10.32.4.18,RDP\n" +
        "SGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,VNC\n" +
        "SGU,\"St. George, UT\",Copy station,hw-copy-station-04,10.32.4.13,VNC\n" +
        "BUY,\"Burlington, NC\",Windows workstation,buy-imgwork01,10.64.64.5,RDP\n" +
        "BUY,\"Burlington, NC\",Copy station,hw-copy-station-07,10.64.64.7,VNC\n" +
        "HDC,\"Hammond, LA\",Windows workstation,hdc-imgwork01,10.36.36.6,RDP\n" +
        "HDC,\"Hammond, LA\",Copy station,hw-copy-station-09,10.36.36.5,VNC\n" +
        "SXK,\"Sioux Center, IA\",Windows workstation,sxk-imgwork01,10.37.37.6,RDP\n" +
        "SXK,\"Sioux Center, IA\",Copy station,hw-copy-station-10,10.37.37.8,VNC\n";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"copy_station_info_{Guid.NewGuid():N}.csv");

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    private string Write(string content)
    {
        File.WriteAllText(_path, content);
        return _path;
    }

    [Fact]
    public void Load_SuppliedNineRows_GroupsIntoFourOrderedLocations()
    {
        var entries = CopyStationCsvParser.Load(Write(NineRows));

        Assert.Equal(9, entries.Count);
        Assert.Equal(["BUY", "HDC", "SGU", "SXK"], entries.Select(e => e.LocationCode).Distinct());
        // Windows workstation first inside each group, then copy stations by name.
        Assert.Equal("buy-imgwork01", entries[0].DeviceName);
        Assert.Equal("hw-copy-station-07", entries[1].DeviceName);
        Assert.Equal(["sgu-imgwork01", "hw-copy-station-03", "hw-copy-station-04"],
            entries.Where(e => e.LocationCode == "SGU").Select(e => e.DeviceName));
    }

    [Fact]
    public void Load_QuotedLocationWithComma_ParsesAndBuildsVisibleIdentifier()
    {
        var entries = CopyStationCsvParser.Load(Write(NineRows));
        var station = entries.Single(e => e.DeviceName == "hw-copy-station-03");

        Assert.Equal("St. George, UT", station.Location);
        Assert.Equal("St. George, UT-Copy station", station.VisibleIdentifier);
        Assert.Equal("SGU - St. George, UT", station.GroupHeader);
    }

    [Fact]
    public void Load_HeadersAreTrimmedAndCaseInsensitive()
    {
        var csv = " location code , LOCATION ,device type , Device name , ip address , remote ACCESS \n" +
                  "SGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,vnc\n";
        var entries = CopyStationCsvParser.Load(Write(csv));
        Assert.Single(entries);
        Assert.Equal("vnc", entries[0].RemoteAccess); // retained as trimmed original text
    }

    [Theory]
    [InlineData("Location Code")]
    [InlineData("Location")]
    [InlineData("Device Type")]
    [InlineData("Device Name")]
    [InlineData("IP Address")]
    [InlineData("Remote Access")]
    public void Load_MissingRequiredColumn_Throws(string column)
    {
        var header = string.Join(",", Header.Split(',').Where(h => h != column));
        var ex = Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(header + "\nx,y,z,w\n")));
        Assert.Contains(column, ex.Message);
    }

    [Theory]
    [InlineData(",\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,VNC", "Location Code")]
    [InlineData("SGU,,Copy station,hw-copy-station-03,10.32.4.15,VNC", "Location")]
    [InlineData("SGU,\"St. George, UT\",,hw-copy-station-03,10.32.4.15,VNC", "Device Type")]
    [InlineData("SGU,\"St. George, UT\",Copy station,,10.32.4.15,VNC", "Device Name")]
    [InlineData("SGU,\"St. George, UT\",Copy station,hw-copy-station-03,,VNC", "IP Address")]
    [InlineData("SGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,", "Remote Access")]
    public void Load_BlankRequiredField_ThrowsWithRowNumber(string row, string column)
    {
        var ex = Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(Header + "\n" + row + "\n")));
        Assert.Contains("row 2", ex.Message);
        Assert.Contains(column, ex.Message);
    }

    [Theory]
    [InlineData("10.32.4")]
    [InlineData("10.32.4.256")]
    [InlineData("2001:db8::1")]
    [InlineData("not-an-ip")]
    public void Load_InvalidIpv4_Throws(string ip)
    {
        var csv = Header + $"\nSGU,\"St. George, UT\",Copy station,hw-copy-station-03,{ip},VNC\n";
        Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(csv)));
    }

    [Fact]
    public void Load_UnsupportedRemoteAccess_Throws()
    {
        var csv = Header + "\nSGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,Telnet\n";
        var ex = Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(csv)));
        Assert.Contains("Remote Access", ex.Message);
    }

    [Fact]
    public void Load_SshRemoteAccess_IsAccepted()
    {
        // v7.11.9: SSH marks a copy station without VNC (the Rochester lab).
        var csv = Header + "\nLAB,Rochester,Copy station,hw-copy-station-05,10.112.11.15,SSH\n";
        var entry = Assert.Single(CopyStationCsvParser.Load(Write(csv)));
        Assert.Equal("SSH", entry.RemoteAccess);
    }

    [Theory]
    [InlineData("SSH", true)]
    [InlineData("ssh", true)]
    [InlineData("VNC", false)]
    [InlineData("RDP", false)]
    public void IsSshOnly_OnlyForRemoteAccessSsh(string remoteAccess, bool expected)
    {
        var entry = new CopyStationEntry("LAB", "Rochester", "Copy station", "hw-copy-station-05", "10.112.11.15", remoteAccess);
        Assert.Equal(expected, entry.IsSshOnly);
    }

    [Fact]
    public void Load_DuplicateNameWithDifferentIp_Throws()
    {
        var csv = Header +
            "\nSGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,VNC" +
            "\nSGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.16,VNC\n";
        Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(csv)));
    }

    [Fact]
    public void Load_DuplicateIpWithDifferentName_Throws()
    {
        var csv = Header +
            "\nSGU,\"St. George, UT\",Copy station,hw-copy-station-03,10.32.4.15,VNC" +
            "\nSGU,\"St. George, UT\",Copy station,hw-copy-station-99,10.32.4.15,VNC\n";
        Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(csv)));
    }

    [Fact]
    public void Load_HeaderOnlyOrEmpty_Throws()
    {
        Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(Header + "\n")));
        Assert.Throws<InvalidDataException>(() => CopyStationCsvParser.Load(Write(string.Empty)));
    }

    [Fact]
    public void Load_MissingFile_ThrowsFileNotFound()
    {
        Assert.Throws<FileNotFoundException>(() => CopyStationCsvParser.Load(_path + ".missing"));
    }

    [Fact]
    public void Sort_UnknownDeviceTypeSortsAfterKnownTypes()
    {
        var sorted = CopyStationCsvParser.Sort(
        [
            new CopyStationEntry("SGU", "St. George, UT", "Printer", "p1", "10.0.0.3", "RDP"),
            new CopyStationEntry("SGU", "St. George, UT", "Copy station", "c1", "10.0.0.2", "VNC"),
            new CopyStationEntry("SGU", "St. George, UT", "Windows workstation", "w1", "10.0.0.1", "RDP"),
        ]);
        Assert.Equal(["w1", "c1", "p1"], sorted.Select(e => e.DeviceName));
    }
}
