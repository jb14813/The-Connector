using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class InstalledLaunchGuardTests
{
    [Theory]
    [InlineData(@"C:\Users\test\AppData\Local\TheConnector\App\TheConnector.exe", true)]
    [InlineData(@"c:/users/test/appdata/local/theconnector/app/theconnector.EXE", true)]
    [InlineData(@"\\server\share\TheConnector\TheConnector.exe", false)]
    [InlineData(@"Z:\TheConnector\TheConnector.exe", false)]
    [InlineData(@"C:\Testing_env\TheConnector\TheConnector.exe", false)]
    [InlineData(@"C:\Users\test\AppData\Local\TheConnector\App.old\TheConnector.exe", false)]
    [InlineData(@"C:\Users\test\AppData\Local\TheConnector\App\TheConnector.payload", false)]
    [InlineData(@"C:\Users\other\AppData\Local\TheConnector\App\TheConnector.exe", false)]
    [InlineData("TheConnector.exe", false)]
    [InlineData(null, false)]
    public void IsInstalledLocation_OnlyAllowsThisUsersInstalledExecutable(string? path, bool expected)
    {
        Assert.Equal(expected, InstalledLaunchGuard.IsInstalledLocation(
            path, @"C:\Users\test\AppData\Local"));
    }
}
