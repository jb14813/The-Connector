using System;
using System.IO;
using System.Runtime.InteropServices;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class ShortcutServiceTests
{
    [Fact]
    public void GetInstalledExePath_EndsWithExpectedFilename()
    {
        var path = ShortcutService.GetInstalledExePath();

        Assert.EndsWith("TheConnector.exe", path);
        Assert.Contains(Path.Combine("App", "TheConnector.exe"), path);
        Assert.True(Path.IsPathRooted(path));
    }

    [Fact]
    public void GetDesktopShortcutPath_EndsWithLnk()
    {
        var path = ShortcutService.GetDesktopShortcutPath();

        Assert.EndsWith("The Connector.lnk", path);
        Assert.True(Path.IsPathRooted(path));
    }

    [Fact]
    public void GetStartMenuShortcutPath_ContainsProgramsFolder()
    {
        var path = ShortcutService.GetStartMenuShortcutPath();

        Assert.Contains(Path.Combine("Programs", "The Connector"), path);
        Assert.EndsWith("The Connector.lnk", path);
        Assert.True(Path.IsPathRooted(path));
    }

    [Fact]
    public void TryCreateShortcut_PathWithoutDirectory_ReturnsFailure()
    {
        var result = ShortcutService.TryCreateShortcut(
            "TheConnector.exe",
            "The Connector.lnk",
            "Desktop");

        Assert.False(result.Success);
        Assert.Equal("Could not resolve shortcut directory.", result.Message);
    }

    [Fact]
    public void TryCreateShortcut_DirectoryPathOccupiedByFile_ReturnsFailureWithoutDamagingBlocker()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-ShortcutTests-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(testRoot);
            var blockedDirectory = Path.Combine(testRoot, "blocked");
            File.WriteAllText(blockedDirectory, "keep");
            var shortcutPath = Path.Combine(blockedDirectory, "The Connector.lnk");

            var result = ShortcutService.TryCreateShortcut(
                targetPath: Path.Combine(testRoot, "TheConnector.exe"),
                shortcutPath,
                displayName: "Desktop");

            Assert.False(result.Success);
            Assert.StartsWith("Could not create the Desktop shortcut:", result.Message);
            Assert.Equal("keep", File.ReadAllText(blockedDirectory));
            Assert.False(File.Exists(shortcutPath));
        }
        finally
        {
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    [StaFact(Timeout = 10_000)]
    public void TryCreateShortcut_ValidPaths_CreatesShortcut()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-ShortcutTests-{Guid.NewGuid():N}");
        var targetPath = Path.Combine(testRoot, "App", "TheConnector.exe");
        var shortcutPath = Path.Combine(testRoot, "Links", "The Connector.lnk");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllBytes(targetPath, []);

            var result = ShortcutService.TryCreateShortcut(targetPath, shortcutPath, "Desktop");

            Assert.True(result.Success, result.Message);
            Assert.Equal("Desktop shortcut created.", result.Message);
            Assert.True(File.Exists(shortcutPath));
            Assert.NotEmpty(File.ReadAllBytes(shortcutPath));

            var shortcut = ReadShortcut(shortcutPath);
            Assert.Equal(Path.GetFullPath(targetPath), Path.GetFullPath(shortcut.TargetPath), ignoreCase: true);
            Assert.Equal(
                Path.GetFullPath(Path.GetDirectoryName(targetPath)!),
                Path.GetFullPath(shortcut.WorkingDirectory),
                ignoreCase: true);
        }
        finally
        {
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    private static (string TargetPath, string WorkingDirectory) ReadShortcut(string shortcutPath)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        Assert.NotNull(shellType);

        object? shell = Activator.CreateInstance(shellType);
        Assert.NotNull(shell);

        try
        {
            dynamic shellDispatch = shell;
            object shortcut = shellDispatch.CreateShortcut(shortcutPath);
            try
            {
                dynamic shortcutDispatch = shortcut;
                return ((string)shortcutDispatch.TargetPath, (string)shortcutDispatch.WorkingDirectory);
            }
            finally
            {
                Marshal.ReleaseComObject(shortcut);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }
    }

}
