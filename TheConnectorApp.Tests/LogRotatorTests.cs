using System;
using System.Globalization;
using System.IO;
using System.Linq;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class LogRotatorTests : IDisposable
{
    private readonly string _dir;
    private readonly string _logPath;

    public LogRotatorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(),
            "LogRotatorTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _logPath = Path.Combine(_dir, "test.log");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void CheckAndRoll_HotFileMissing_NoRotation()
    {
        var rolled = LogRotator.CheckAndRoll(_logPath, maxSizeBytes: 100, maxBackups: 5,
            lastWriteDate: DateTime.MinValue);
        Assert.False(rolled);
    }

    [Fact]
    public void CheckAndRoll_BelowSize_NoRotation()
    {
        File.WriteAllText(_logPath, new string('x', 50));
        var rolled = LogRotator.CheckAndRoll(_logPath, maxSizeBytes: 100, maxBackups: 5,
            lastWriteDate: DateTime.Today);
        Assert.False(rolled);
        Assert.True(File.Exists(_logPath));
    }

    [Fact]
    public void CheckAndRoll_SizeExceeded_UsesInvariantGregorianBackupName()
    {
        File.WriteAllText(_logPath, new string('x', 200));
        var now = new DateTime(2026, 4, 24, 10, 0, 0);
        var originalCulture = CultureInfo.CurrentCulture;
        bool rolled;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            rolled = LogRotator.CheckAndRoll(_logPath, maxSizeBytes: 100, maxBackups: 5,
                lastWriteDate: now.Date, nowLocal: now);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
        Assert.True(rolled);
        Assert.False(File.Exists(_logPath));
        Assert.True(File.Exists(_logPath + ".2026-04-24"));
        Assert.Equal(new string('x', 200), File.ReadAllText(_logPath + ".2026-04-24"));
    }

    [Fact]
    public void CheckAndRoll_DateChanged_RollsUsingPriorDate()
    {
        File.WriteAllText(_logPath, "content");
        var yesterday = new DateTime(2026, 4, 23);
        var today = new DateTime(2026, 4, 24, 0, 5, 0);

        var rolled = LogRotator.CheckAndRoll(_logPath, maxSizeBytes: 10_000, maxBackups: 5,
            lastWriteDate: yesterday, nowLocal: today);
        Assert.True(rolled);
        // The rolled file should carry YESTERDAY's date — it captures yesterday's content.
        Assert.True(File.Exists(_logPath + ".2026-04-23"));
        Assert.Equal("content", File.ReadAllText(_logPath + ".2026-04-23"));
    }

    [Fact]
    public void CheckAndRoll_ExactlyAtSizeLimit_DoesNotRotate()
    {
        var content = new string('x', 100);
        File.WriteAllText(_logPath, content);
        var now = new DateTime(2026, 4, 24, 10, 0, 0);

        var rolled = LogRotator.CheckAndRoll(
            _logPath,
            maxSizeBytes: 100,
            maxBackups: 5,
            lastWriteDate: now.Date,
            nowLocal: now);

        Assert.False(rolled);
        Assert.Equal(content, File.ReadAllText(_logPath));
        Assert.Empty(EnumerateBackupNames());
    }

    [Fact]
    public void CheckAndRoll_FutureLastWriteDate_DoesNotRotate()
    {
        File.WriteAllText(_logPath, "content");
        var now = new DateTime(2026, 4, 24, 10, 0, 0);

        var rolled = LogRotator.CheckAndRoll(
            _logPath,
            maxSizeBytes: 100,
            maxBackups: 5,
            lastWriteDate: new DateTime(2026, 4, 25),
            nowLocal: now);

        Assert.False(rolled);
        Assert.Equal("content", File.ReadAllText(_logPath));
    }

    [Fact]
    public void CheckAndRoll_SizeAndDateTriggers_PrefersPriorContentDate()
    {
        var content = new string('x', 200);
        File.WriteAllText(_logPath, content);
        var yesterday = new DateTime(2026, 4, 23);
        var today = new DateTime(2026, 4, 24, 0, 5, 0);

        var rolled = LogRotator.CheckAndRoll(
            _logPath,
            maxSizeBytes: 100,
            maxBackups: 5,
            lastWriteDate: yesterday,
            nowLocal: today);

        Assert.True(rolled);
        Assert.False(File.Exists(_logPath));
        Assert.Equal(content, File.ReadAllText(_logPath + ".2026-04-23"));
        Assert.False(File.Exists(_logPath + ".2026-04-24"));
    }

    [Fact]
    public void CheckAndRoll_RenameBlocked_ReturnsFalseAndPreservesHotFile()
    {
        var content = new string('x', 200);
        File.WriteAllText(_logPath, content);
        var now = new DateTime(2026, 4, 24, 10, 0, 0);

        bool rolled;
        using (File.Open(_logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            rolled = LogRotator.CheckAndRoll(
                _logPath,
                maxSizeBytes: 100,
                maxBackups: 5,
                lastWriteDate: now.Date,
                nowLocal: now);
        }

        Assert.False(rolled);
        Assert.Equal(content, File.ReadAllText(_logPath));
        Assert.False(File.Exists(_logPath + ".2026-04-24"));
    }

    [Fact]
    public void CheckAndRoll_SameDayCollision_AppendsNumericSuffix()
    {
        var now = new DateTime(2026, 4, 24, 10, 0, 0);

        // First roll — plain dated name.
        File.WriteAllText(_logPath, new string('x', 200));
        LogRotator.CheckAndRoll(_logPath, 100, 5, now.Date, now);
        Assert.True(File.Exists(_logPath + ".2026-04-24"));
        Assert.Equal(new string('x', 200), File.ReadAllText(_logPath + ".2026-04-24"));

        // Second roll same day — must get ".1" suffix.
        File.WriteAllText(_logPath, new string('y', 200));
        LogRotator.CheckAndRoll(_logPath, 100, 5, now.Date, now);
        Assert.True(File.Exists(_logPath + ".2026-04-24.1"));
        Assert.Equal(new string('y', 200), File.ReadAllText(_logPath + ".2026-04-24.1"));

        // Third roll — ".2"
        File.WriteAllText(_logPath, new string('z', 200));
        LogRotator.CheckAndRoll(_logPath, 100, 5, now.Date, now);
        Assert.True(File.Exists(_logPath + ".2026-04-24.2"));
        Assert.Equal(new string('z', 200), File.ReadAllText(_logPath + ".2026-04-24.2"));
    }

    [Fact]
    public void CheckAndRoll_Success_PrunesToRetentionCap()
    {
        for (int day = 20; day <= 22; day++)
        {
            var backup = _logPath + $".2026-04-{day:00}";
            File.WriteAllText(backup, $"day-{day}");
            File.SetLastWriteTimeUtc(
                backup,
                new DateTime(2026, 4, day, 0, 0, 0, DateTimeKind.Utc));
        }
        File.WriteAllText(_logPath, new string('x', 200));
        File.SetLastWriteTimeUtc(
            _logPath,
            new DateTime(2026, 4, 24, 10, 0, 0, DateTimeKind.Utc));
        var now = new DateTime(2026, 4, 24, 10, 0, 0);

        var rolled = LogRotator.CheckAndRoll(
            _logPath,
            maxSizeBytes: 100,
            maxBackups: 2,
            lastWriteDate: now.Date,
            nowLocal: now);

        Assert.True(rolled);
        Assert.Equal(
            new[] { "test.log.2026-04-22", "test.log.2026-04-24" },
            Directory.EnumerateFiles(_dir, "test.log.*")
                .Select(Path.GetFileName)
                .OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void PruneBackups_KeepsNewestN()
    {
        // Create 6 backups with staggered write times.
        for (int i = 0; i < 6; i++)
        {
            var p = _logPath + ".2026-04-" + (20 + i).ToString("00");
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, new DateTime(2026, 4, 20 + i, 0, 0, 0, DateTimeKind.Utc));
        }

        LogRotator.PruneBackups(_logPath, maxBackups: 3);

        // The 3 newest (25, 24, 23) survive; the 3 oldest (20, 21, 22) are deleted.
        var remaining = Directory.EnumerateFiles(_dir, "test.log.*")
            .Select(Path.GetFileName)
            .OrderBy(n => n)
            .ToArray();
        Assert.Equal(3, remaining.Length);
        Assert.Contains("test.log.2026-04-23", remaining);
        Assert.Contains("test.log.2026-04-24", remaining);
        Assert.Contains("test.log.2026-04-25", remaining);
    }

    [Fact]
    public void PruneBackups_HotFilePresent_NeverPrunesHotFile()
    {
        File.WriteAllText(_logPath, "hot content");
        File.SetLastWriteTimeUtc(
            _logPath,
            new DateTime(2026, 4, 19, 0, 0, 0, DateTimeKind.Utc));
        for (int day = 20; day <= 22; day++)
        {
            var backup = _logPath + $".2026-04-{day:00}";
            File.WriteAllText(backup, $"day-{day}");
            File.SetLastWriteTimeUtc(
                backup,
                new DateTime(2026, 4, day, 0, 0, 0, DateTimeKind.Utc));
        }

        LogRotator.PruneBackups(_logPath, maxBackups: 2);

        Assert.Equal("hot content", File.ReadAllText(_logPath));
        Assert.Equal(
            new[] { "test.log.2026-04-21", "test.log.2026-04-22" },
            EnumerateBackupNames());
    }

    [Fact]
    public void PruneBackups_ZeroOrNegativeCap_IsNoOp()
    {
        File.WriteAllText(_logPath + ".2026-04-24", "x");
        LogRotator.PruneBackups(_logPath, maxBackups: 0);
        Assert.True(File.Exists(_logPath + ".2026-04-24"));

        LogRotator.PruneBackups(_logPath, maxBackups: -1);
        Assert.True(File.Exists(_logPath + ".2026-04-24"));
    }

    [Fact]
    public void PruneBackups_LockedOldBackup_DoesNotBlockOtherDeletions()
    {
        var backups = Enumerable.Range(20, 4)
            .Select(day => _logPath + $".2026-04-{day:00}")
            .ToArray();
        for (var i = 0; i < backups.Length; i++)
        {
            File.WriteAllText(backups[i], $"day-{20 + i}");
            File.SetLastWriteTimeUtc(
                backups[i],
                new DateTime(2026, 4, 20 + i, 0, 0, 0, DateTimeKind.Utc));
        }

        using (File.Open(backups[1], FileMode.Open, FileAccess.Read, FileShare.None))
        {
            LogRotator.PruneBackups(_logPath, maxBackups: 1);

            Assert.False(File.Exists(backups[0]));
            Assert.True(File.Exists(backups[1]));
            Assert.False(File.Exists(backups[2]));
            Assert.True(File.Exists(backups[3]));
        }
    }

    private string[] EnumerateBackupNames() => Directory
        .EnumerateFiles(_dir)
        .Where(path => Path.GetFileName(path).StartsWith("test.log.", StringComparison.Ordinal))
        .Select(Path.GetFileName)
        .OrderBy(name => name, StringComparer.Ordinal)
        .ToArray()!;
}
