using System;
using System.Collections.Generic;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class RdpLauncherTests
{
    [Fact]
    public void LaunchMstsc_SameHostAcrossInstances_UsesIndependentSessionFiles()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-launcher-");
        try
        {
            var first = new RdpLauncher(root.FullName);
            var second = new RdpLauncher(root.FullName);

            var firstLaunch = Assert.IsType<System.Diagnostics.ProcessStartInfo>(first.LaunchMstsc(
                "10.1.2.3",
                "first-user",
                desiredWidth: 1920,
                desiredHeight: 1080,
                smartSizing: true,
                clipboardEnabled: true,
                autoReconnect: false,
                mapAllDrives: false,
                extraFolders: []));
            var secondLaunch = Assert.IsType<System.Diagnostics.ProcessStartInfo>(second.LaunchMstsc(
                "10.1.2.3",
                "second-user",
                desiredWidth: 1280,
                desiredHeight: 720,
                smartSizing: false,
                clipboardEnabled: false,
                autoReconnect: true,
                mapAllDrives: false,
                extraFolders: []));

            Assert.Equal("mstsc.exe", firstLaunch.FileName);
            Assert.True(firstLaunch.UseShellExecute);
            Assert.Equal("mstsc.exe", secondLaunch.FileName);
            Assert.True(secondLaunch.UseShellExecute);

            var firstPath = firstLaunch.Arguments.Trim('"');
            var secondPath = secondLaunch.Arguments.Trim('"');
            Assert.NotEqual(firstPath, secondPath);
            Assert.StartsWith(Path.Combine(root.FullName, "rdp") + Path.DirectorySeparatorChar, firstPath);
            Assert.StartsWith(Path.Combine(root.FullName, "rdp") + Path.DirectorySeparatorChar, secondPath);

            var firstLines = File.ReadAllLines(firstPath);
            Assert.Contains("username:s:first-user", firstLines);
            Assert.Contains("desktopwidth:i:1920", firstLines);
            Assert.Contains("desktopheight:i:1080", firstLines);
            Assert.Contains("smart sizing:i:1", firstLines);
            Assert.Contains("redirectclipboard:i:1", firstLines);
            Assert.Contains("autoreconnection enabled:i:0", firstLines);

            var secondLines = File.ReadAllLines(secondPath);
            Assert.Contains("username:s:second-user", secondLines);
            Assert.Contains("desktopwidth:i:1280", secondLines);
            Assert.Contains("desktopheight:i:720", secondLines);
            Assert.Contains("smart sizing:i:0", secondLines);
            Assert.Contains("redirectclipboard:i:0", secondLines);
            Assert.Contains("autoreconnection enabled:i:1", secondLines);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LaunchMstsc_MapAllDrives_ClampsAndSanitizesRdpValues()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-launcher-");
        try
        {
            var launcher = new RdpLauncher(root.FullName);

            var launch = Assert.IsType<System.Diagnostics.ProcessStartInfo>(launcher.LaunchMstsc(
                "2001:db8::1",
                "DOMAIN\\user\r\nscreen mode id:i:2",
                desiredWidth: 1,
                desiredHeight: 1,
                smartSizing: true,
                clipboardEnabled: false,
                autoReconnect: true,
                mapAllDrives: true,
                extraFolders: []));

            Assert.Equal("mstsc.exe", launch.FileName);
            Assert.True(launch.UseShellExecute);

            var rdpPath = launch.Arguments.Trim('"');
            Assert.StartsWith(Path.Combine(root.FullName, "rdp") + Path.DirectorySeparatorChar, rdpPath);
            Assert.Contains("connector-2001_db8__1-", Path.GetFileName(rdpPath));

            var lines = File.ReadAllLines(rdpPath);
            Assert.Contains("full address:s:[2001:db8::1]", lines);
            Assert.Contains("desktopwidth:i:640", lines);
            Assert.Contains("desktopheight:i:480", lines);
            Assert.Contains("drivestoredirect:s:*", lines);
            Assert.Contains("username:s:DOMAIN\\userscreen mode id:i:2", lines);
            Assert.DoesNotContain("screen mode id:i:2", lines);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LaunchMstsc_RdpDirectoryOccupiedByFile_ReturnsFailureDetails()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-launcher-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "rdp"), "occupied");
            var launcher = new RdpLauncher(root.FullName);

            var launch = launcher.LaunchMstsc(
                "10.1.2.3",
                "user",
                desiredWidth: 1920,
                desiredHeight: 1080,
                smartSizing: true,
                clipboardEnabled: true,
                autoReconnect: true,
                mapAllDrives: false,
                extraFolders: []);

            Assert.Null(launch);
            Assert.StartsWith("Could not start RDP:", launcher.LastLaunchError);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LaunchMstsc_ExtraFolders_MapsAndRedirectsOnlyExistingFolders()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-launcher-");
        try
        {
            var firstFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "first")).FullName;
            var secondFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "second")).FullName;
            var missingFolder = Path.Combine(root.FullName, "missing");
            var mapCalls = new List<(char Drive, string Folder)>();
            var unmapCalls = new List<string>();
            var launcher = new RdpLauncher(
                root.FullName,
                getExistingDrives: () => [],
                tryMapDrive: (drive, folder) =>
                {
                    mapCalls.Add((drive, folder));
                    return true;
                },
                tryUnmapDrive: drive =>
                {
                    unmapCalls.Add(drive);
                    return true;
                });

            var launch = Assert.IsType<System.Diagnostics.ProcessStartInfo>(launcher.LaunchMstsc(
                "10.1.2.3",
                "user",
                desiredWidth: 1920,
                desiredHeight: 1080,
                smartSizing: true,
                clipboardEnabled: true,
                autoReconnect: true,
                mapAllDrives: false,
                extraFolders: [firstFolder, missingFolder, secondFolder]));

            var lines = File.ReadAllLines(launch.Arguments.Trim('"'));
            Assert.Contains("drivestoredirect:s:Z:;Y:", lines);
            Assert.Equal(
                [(Drive: 'Z', Folder: firstFolder), (Drive: 'Y', Folder: secondFolder)],
                mapCalls);

            launcher.CleanupTempDrives();
            Assert.Equal(["Z", "Y"], unmapCalls);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void CleanupTempDrives_FailedUnmap_IsRetriedUntilSuccessful()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-launcher-");
        try
        {
            var unmapResults = new Queue<bool>([false, true]);
            var unmapCalls = new List<string>();
            var launcher = new RdpLauncher(
                root.FullName,
                getExistingDrives: () => [],
                tryMapDrive: (_, _) => true,
                tryUnmapDrive: drive =>
                {
                    unmapCalls.Add(drive);
                    return unmapResults.Dequeue();
                });

            Assert.Equal(["Z"], launcher.CreateSubstDrives([root.FullName]));

            launcher.CleanupTempDrives();
            launcher.CleanupTempDrives();
            launcher.CleanupTempDrives();

            Assert.Equal(["Z", "Z"], unmapCalls);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LaunchMstsc_NewAttempt_ClearsPriorDriveWarning()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-launcher-");
        try
        {
            var existingDrives = new List<string>();
            for (char drive = 'D'; drive <= 'Z'; drive++)
            {
                existingDrives.Add(drive.ToString());
            }

            var launcher = new RdpLauncher(
                root.FullName,
                getExistingDrives: () => existingDrives,
                tryMapDrive: (_, _) => throw new InvalidOperationException("No mapping should be attempted."),
                tryUnmapDrive: _ => true);

            Assert.Empty(launcher.CreateSubstDrives([root.FullName]));
            Assert.Equal(
                "Could not map folder for RDP: no free drive letters are available.",
                launcher.LastDriveWarning);

            var launch = launcher.LaunchMstsc(
                "10.1.2.3",
                "user",
                desiredWidth: 1920,
                desiredHeight: 1080,
                smartSizing: true,
                clipboardEnabled: true,
                autoReconnect: true,
                mapAllDrives: true,
                extraFolders: []);

            Assert.NotNull(launch);
            Assert.Null(launcher.LastDriveWarning);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryGetFreeDriveLetter_EmptySet_ReturnsZ()
    {
        // Arrange
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Act
        var result = RdpLauncher.TryGetFreeDriveLetter(existing, out var letter);

        // Assert
        Assert.True(result);
        Assert.Equal('Z', letter);
    }

    [Fact]
    public void TryGetFreeDriveLetter_OnlyZTaken_ReturnsY()
    {
        // Arrange
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Z" };

        // Act
        var result = RdpLauncher.TryGetFreeDriveLetter(existing, out var letter);

        // Assert
        Assert.True(result);
        Assert.Equal('Y', letter);
    }

    [Fact]
    public void TryGetFreeDriveLetter_AllLettersTaken_ReturnsFalse()
    {
        // Arrange - Fill all letters from D to Z
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'D'; c <= 'Z'; c++)
        {
            existing.Add(c.ToString());
        }

        // Act
        var result = RdpLauncher.TryGetFreeDriveLetter(existing, out var letter);

        // Assert
        Assert.False(result);
        Assert.Equal('\0', letter);
    }

    [Fact]
    public void TryGetFreeDriveLetter_OnlyDAvailable_ReturnsD()
    {
        // Arrange - Fill all letters except D
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'E'; c <= 'Z'; c++)
        {
            existing.Add(c.ToString());
        }

        // Act
        var result = RdpLauncher.TryGetFreeDriveLetter(existing, out var letter);

        // Assert
        Assert.True(result);
        Assert.Equal('D', letter);
    }
    [Fact]
    public void LaunchMstsc_PromptForCredentials_WritesPromptOneAndEmptyDriveRedirect()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-prompt-");
        try
        {
            var launcher = new RdpLauncher(root.FullName);

            var launch = Assert.IsType<System.Diagnostics.ProcessStartInfo>(launcher.LaunchMstsc(
                "10.1.2.3",
                "DEMO\tech",
                desiredWidth: 1920,
                desiredHeight: 1080,
                smartSizing: true,
                clipboardEnabled: true,
                autoReconnect: false,
                mapAllDrives: false,
                extraFolders: [],
                promptForCredentials: true));

            var rdpPath = launch.Arguments.Trim('"');
            var text = File.ReadAllLines(rdpPath);

            Assert.Contains("prompt for credentials:i:1", text);
            Assert.DoesNotContain("prompt for credentials:i:0", text);
            // Copy stations map no drives at all.
            Assert.Contains("drivestoredirect:s:", text);
            Assert.DoesNotContain("drivestoredirect:s:*", text);
            // The username still rides along so the Windows prompt is prefilled.
            Assert.Contains("username:s:DEMO\tech", text);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LaunchMstsc_DefaultPromptArgument_KeepsTheAircraftBehavior()
    {
        var root = Directory.CreateTempSubdirectory("tc-rdp-noprompt-");
        try
        {
            var launcher = new RdpLauncher(root.FullName);

            var launch = Assert.IsType<System.Diagnostics.ProcessStartInfo>(launcher.LaunchMstsc(
                "10.1.2.3",
                "aircraft-user",
                desiredWidth: 1920,
                desiredHeight: 1080,
                smartSizing: true,
                clipboardEnabled: true,
                autoReconnect: false,
                mapAllDrives: true,
                extraFolders: []));

            var text = File.ReadAllLines(launch.Arguments.Trim('"'));

            Assert.Contains("prompt for credentials:i:0", text);
            Assert.Contains("drivestoredirect:s:*", text);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
