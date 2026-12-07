using System.IO;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

// AppPaths is process-static; every test restores the overrides in finally.
public sealed class AppPathsCopyCsvPathTests
{
    [Fact]
    public void CopyCsvPath_IsSiblingOfExplicitOverride()
    {
        AppPaths.SetPathOverrides(@"C:\share\Reports\aircraft_ip_report.csv", null);
        try
        {
            Assert.Equal(@"C:\share\Reports\copy_station_info.csv", AppPaths.CopyCsvPath);
        }
        finally
        {
            AppPaths.SetPathOverrides(null, null);
        }
    }

    [Fact]
    public void CopyCsvPath_FollowsResolvedDefaultWhenNoOverride()
    {
        AppPaths.SetPathOverrides(null, null);
        var expected = Path.Combine(Path.GetDirectoryName(AppPaths.CsvPath)!, "copy_station_info.csv");
        Assert.Equal(expected, AppPaths.CopyCsvPath);
    }

    [Fact]
    public void CopyCsvPath_IsNullWhenAircraftPathHasNoParentDirectory()
    {
        AppPaths.SetPathOverrides("aircraft_ip_report.csv", null); // bare filename, no directory
        try
        {
            Assert.Null(AppPaths.CopyCsvPath);
        }
        finally
        {
            AppPaths.SetPathOverrides(null, null);
        }
    }

    [Fact]
    public void CopyCsvPath_TracksOverrideChangesWithoutASecondSetting()
    {
        try
        {
            AppPaths.SetPathOverrides(@"D:\one\Reports\aircraft_ip_report.csv", null);
            var first = AppPaths.CopyCsvPath;
            AppPaths.SetPathOverrides(@"E:\two\Reports\aircraft_ip_report.csv", null);
            var second = AppPaths.CopyCsvPath;
            Assert.Equal(@"D:\one\Reports\copy_station_info.csv", first);
            Assert.Equal(@"E:\two\Reports\copy_station_info.csv", second);
        }
        finally
        {
            AppPaths.SetPathOverrides(null, null);
        }
    }
}
