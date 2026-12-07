using System;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class LegacyLogSweeperTests : IDisposable
{
    private readonly string _dir;

    public LegacyLogSweeperTests()
    {
        _dir = Path.Combine(Path.GetTempPath(),
            "LegacyLogSweeperTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void RunOnce_SweepsLegacyFiles_AndPlantsMarker()
    {
        File.WriteAllText(Path.Combine(_dir, "ssh-20260101_120000.log"), "old");
        File.WriteAllText(Path.Combine(_dir, "ssh-20260401_120000.log"), "old");
        File.WriteAllText(Path.Combine(_dir, "ccs-ftp-20260101_120000.log"), "old");
        File.WriteAllText(Path.Combine(_dir, "assistant.log"), "old");
        File.WriteAllText(Path.Combine(_dir, "assistant.log.old"), "old");
        // Don't-touch control files.
        File.WriteAllText(Path.Combine(_dir, "network_traffic.log"), "keep");
        File.WriteAllText(Path.Combine(_dir, "other.txt"), "keep");

        LegacyLogSweeper.RunOnce(_dir);

        Assert.False(File.Exists(Path.Combine(_dir, "ssh-20260101_120000.log")));
        Assert.False(File.Exists(Path.Combine(_dir, "ssh-20260401_120000.log")));
        Assert.False(File.Exists(Path.Combine(_dir, "ccs-ftp-20260101_120000.log")));
        Assert.False(File.Exists(Path.Combine(_dir, "assistant.log")));
        Assert.False(File.Exists(Path.Combine(_dir, "assistant.log.old")));

        // New unified stream and unrelated files must not be touched.
        Assert.True(File.Exists(Path.Combine(_dir, "network_traffic.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "other.txt")));

        // Marker must be present.
        Assert.True(File.Exists(Path.Combine(_dir, ".v64_migrated")));
    }

    [Fact]
    public void RunOnce_MarkerExists_NoFilesDeleted()
    {
        File.WriteAllText(Path.Combine(_dir, ".v64_migrated"), "prior run");
        File.WriteAllText(Path.Combine(_dir, "assistant.log"), "old");
        File.WriteAllText(Path.Combine(_dir, "ssh-20260101_120000.log"), "old");

        LegacyLogSweeper.RunOnce(_dir);

        // Marker gates the sweep — existing legacy files on a fresh install the
        // user might be mid-using should not be touched if a prior migration has
        // already run.
        Assert.True(File.Exists(Path.Combine(_dir, "assistant.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "ssh-20260101_120000.log")));
    }

    [Fact]
    public void RunOnce_MissingDirectory_CreatesItAndMarker()
    {
        var missing = Path.Combine(_dir, "nested", "logs");
        LegacyLogSweeper.RunOnce(missing);

        Assert.True(Directory.Exists(missing));
        Assert.True(File.Exists(Path.Combine(missing, ".v64_migrated")));
    }

    [Fact]
    public void RunOnce_IsIdempotent()
    {
        File.WriteAllText(Path.Combine(_dir, "assistant.log"), "old");
        LegacyLogSweeper.RunOnce(_dir);

        // Recreate a legacy file — a second RunOnce call must NOT sweep it
        // because the marker is already in place.
        File.WriteAllText(Path.Combine(_dir, "assistant.log"), "new content");
        LegacyLogSweeper.RunOnce(_dir);

        Assert.True(File.Exists(Path.Combine(_dir, "assistant.log")));
    }

    [Fact]
    public void RunOnce_LockedLegacyFiles_SkipsThemAndContinues()
    {
        var lockedPrefix = Path.Combine(_dir, "ssh-locked.log");
        var lockedNamed = Path.Combine(_dir, "assistant.log");
        var deletablePrefix = Path.Combine(_dir, "ccs-ftp-delete.log");
        File.WriteAllText(lockedPrefix, "locked");
        File.WriteAllText(lockedNamed, "locked");
        File.WriteAllText(deletablePrefix, "delete");

        using (File.Open(lockedPrefix, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(lockedNamed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            LegacyLogSweeper.RunOnce(_dir);

            Assert.True(File.Exists(lockedPrefix));
            Assert.True(File.Exists(lockedNamed));
            Assert.False(File.Exists(deletablePrefix));
            Assert.True(File.Exists(Path.Combine(_dir, ".v64_migrated")));
        }
    }

    [Fact]
    public void RunOnce_InvalidDirectoryPath_DoesNotThrow()
    {
        var invalidPath = Path.Combine(_dir, "invalid\0path");

        var error = Record.Exception(() => LegacyLogSweeper.RunOnce(invalidPath));

        Assert.Null(error);
    }

    [Fact]
    public void RunOnce_MarkerPathOccupiedByDirectory_DoesNotThrow()
    {
        var markerPath = Path.Combine(_dir, ".v64_migrated");
        var legacyPath = Path.Combine(_dir, "ssh-delete-before-marker.log");
        Directory.CreateDirectory(markerPath);
        File.WriteAllText(legacyPath, "legacy");

        var error = Record.Exception(() => LegacyLogSweeper.RunOnce(_dir));

        Assert.Null(error);
        Assert.False(File.Exists(legacyPath));
        Assert.True(Directory.Exists(markerPath));
    }
}
