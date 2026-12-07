using System;
using System.IO;
using Xunit;
using TheConnectorApp.Services;

namespace TheConnectorApp.Tests;

public class ConfigRefresherTests
{
    [Fact]
    public void Refresh_DefaultNames_CopiesOnlySupportedConfigs()
    {
        using var env = new TempConfigEnv();
        env.CreateBundled("assetpanda.json", "asset config");
        env.CreateBundled("quickbase.json", "quickbase config");
        env.CreateBundled("unrelated.json", "ignore me");

        ConfigRefresher.Refresh(env.BundledDir, env.UserDir);

        Assert.Equal("asset config", File.ReadAllText(Path.Combine(env.UserDir, "assetpanda.json")));
        Assert.Equal("quickbase config", File.ReadAllText(Path.Combine(env.UserDir, "quickbase.json")));
        Assert.False(File.Exists(Path.Combine(env.UserDir, "unrelated.json")));
    }

    [Fact]
    public void Refresh_CopiesBundledWhenUserFileDoesNotExist()
    {
        using var env = new TempConfigEnv();
        env.CreateBundled("quickbase.json", "bundled content");

        ConfigRefresher.Refresh(env.BundledDir, env.UserDir, ["quickbase.json"]);

        Assert.Equal("bundled content", File.ReadAllText(Path.Combine(env.UserDir, "quickbase.json")));
    }

    [Fact]
    public void Refresh_OverwritesStaleUserFile()
    {
        using var env = new TempConfigEnv();
        env.CreateBundled("quickbase.json", "new bundled", daysOld: 0);
        env.CreateUser("quickbase.json", "stale user", daysOld: 5);

        ConfigRefresher.Refresh(env.BundledDir, env.UserDir, ["quickbase.json"]);

        Assert.Equal("new bundled", File.ReadAllText(Path.Combine(env.UserDir, "quickbase.json")));
    }

    [Fact]
    public void Refresh_SkipsWhenTimestampsAreEqual()
    {
        using var env = new TempConfigEnv();
        var timestamp = DateTime.UtcNow.AddDays(-2);
        env.CreateBundled("quickbase.json", "bundled", timestamp);
        env.CreateUser("quickbase.json", "user copy", timestamp);

        ConfigRefresher.Refresh(env.BundledDir, env.UserDir, ["quickbase.json"]);

        Assert.Equal("user copy", File.ReadAllText(Path.Combine(env.UserDir, "quickbase.json")));
    }

    [Fact]
    public void Refresh_SkipsWhenUserFileIsNewer()
    {
        using var env = new TempConfigEnv();
        env.CreateBundled("quickbase.json", "bundled", daysOld: 5);
        env.CreateUser("quickbase.json", "user edited", daysOld: 1);

        ConfigRefresher.Refresh(env.BundledDir, env.UserDir, ["quickbase.json"]);

        Assert.Equal("user edited", File.ReadAllText(Path.Combine(env.UserDir, "quickbase.json")));
    }

    [Fact]
    public void Refresh_HandlesNonexistentBundledDirectory()
    {
        using var env = new TempConfigEnv();
        var missingDir = Path.Combine(env.BundledDir, "nope");

        ConfigRefresher.Refresh(missingDir, env.UserDir, ["quickbase.json"]);

        Assert.Empty(Directory.GetFiles(env.UserDir));
    }

    [Fact]
    public void Refresh_UserDirectoryOccupiedByFile_ReturnsBeforeEnumeratingNames()
    {
        using var env = new TempConfigEnv();
        var occupiedPath = Path.Combine(env.UserDir, "occupied");
        File.WriteAllText(occupiedPath, "keep me");

        var error = Record.Exception(() =>
            ConfigRefresher.Refresh(env.BundledDir, occupiedPath, fileNames: null!));

        Assert.Null(error);
        Assert.Equal("keep me", File.ReadAllText(occupiedPath));
    }

    [Fact]
    public void Refresh_TargetOccupiedByDirectory_DoesNotBlockFollowingConfig()
    {
        using var env = new TempConfigEnv();
        env.CreateBundled("blocked.json", "cannot copy here");
        env.CreateBundled("quickbase.json", "bundled content");
        Directory.CreateDirectory(Path.Combine(env.UserDir, "blocked.json"));

        ConfigRefresher.Refresh(
            env.BundledDir,
            env.UserDir,
            ["blocked.json", "quickbase.json"]);

        Assert.True(Directory.Exists(Path.Combine(env.UserDir, "blocked.json")));
        Assert.Equal("bundled content", File.ReadAllText(Path.Combine(env.UserDir, "quickbase.json")));
    }


    private sealed class TempConfigEnv : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            "ConfigRefresherTests_" + Guid.NewGuid().ToString("N")[..8]);

        public string BundledDir { get; }
        public string UserDir { get; }

        public TempConfigEnv()
        {
            BundledDir = Path.Combine(_root, "bundled");
            UserDir = Path.Combine(_root, "user");
            Directory.CreateDirectory(BundledDir);
            Directory.CreateDirectory(UserDir);
        }

        public void CreateBundled(string name, string content, int daysOld = 0)
        {
            var path = Path.Combine(BundledDir, name);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        }

        public void CreateBundled(string name, string content, DateTime writeTimeUtc)
        {
            var path = Path.Combine(BundledDir, name);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, writeTimeUtc);
        }

        public void CreateUser(string name, string content, int daysOld = 0)
        {
            var path = Path.Combine(UserDir, name);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        }

        public void CreateUser(string name, string content, DateTime writeTimeUtc)
        {
            var path = Path.Combine(UserDir, name);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, writeTimeUtc);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
