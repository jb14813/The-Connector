using System;
using System.IO;
using System.Threading;
using Xunit;
using TheConnectorApp.Modules;

namespace TheConnectorApp.Tests.Modules;

public class StartupModuleTests
{
    [Fact]
    public void RunStartupTasks_RunsInjectedHousekeeping()
    {
        var legacySweepCalls = 0;
        var credentialCleanupCalls = 0;
        using var module = new StartupModule(
            getInstallerPath: () => null,
            startupCheckEnabled: () => false,
            dailyCheckEnabled: () => false,
            lifetimeToken: CancellationToken.None,
            subscribeSystemEvents: false,
            runLegacyLogSweep: () => legacySweepCalls++,
            cleanupTrackedRdpCredentials: () => credentialCleanupCalls++);

        module.RunStartupTasks();

        Assert.Equal(1, legacySweepCalls);
        Assert.Equal(1, credentialCleanupCalls);
    }

    [Fact]
    public void RunStartupTasks_HousekeepingFailuresAreIsolatedInOrder()
    {
        var calls = new System.Collections.Generic.List<string>();
        using var module = new StartupModule(
            getInstallerPath: () => null,
            startupCheckEnabled: () => false,
            dailyCheckEnabled: () => false,
            lifetimeToken: CancellationToken.None,
            subscribeSystemEvents: false,
            runLegacyLogSweep: () =>
            {
                calls.Add("legacy");
                throw new InvalidOperationException("legacy failed");
            },
            cleanupTrackedRdpCredentials: () =>
            {
                calls.Add("credentials");
                throw new InvalidOperationException("credential cleanup failed");
            });

        module.RunStartupTasks();

        Assert.Equal(["legacy", "credentials"], calls);
    }

    [Fact]
    public void Cleanup_DeletesOnlyManagedFilesFromInjectedDirectories()
    {
        var credentialCleanupCalls = 0;
        using var module = new StartupModule(
            getInstallerPath: () => null,
            startupCheckEnabled: () => false,
            dailyCheckEnabled: () => false,
            lifetimeToken: CancellationToken.None,
            subscribeSystemEvents: false,
            runLegacyLogSweep: () => { },
            cleanupTrackedRdpCredentials: () => credentialCleanupCalls++);
        var tempRoot = Directory.CreateTempSubdirectory("tc-startup-cleanup-").FullName;

        try
        {
            var rdpDir = Path.Combine(tempRoot, "rdp");
            var vncDir = Path.Combine(tempRoot, "vnc");
            Directory.CreateDirectory(rdpDir);
            Directory.CreateDirectory(vncDir);
            var rdpFile = Path.Combine(rdpDir, $"connector-10.1.2.3-{Guid.NewGuid():N}.rdp");
            var rdpSentinel = Path.Combine(rdpDir, "keep.txt");
            var vncFile = Path.Combine(vncDir, $"vnc-5900-{Guid.NewGuid():N}.vnc");
            var vncSentinel = Path.Combine(vncDir, "keep.vnc");
            File.WriteAllText(rdpFile, "rdp");
            File.WriteAllText(rdpSentinel, "keep");
            File.WriteAllText(vncFile, "vnc");
            File.WriteAllText(vncSentinel, "keep");

            module.Cleanup(
                localDataRootOverride: tempRoot,
                vncTempDirectoryOverride: vncDir);

            Assert.False(File.Exists(rdpFile));
            Assert.True(File.Exists(rdpSentinel));
            Assert.False(File.Exists(vncFile));
            Assert.True(File.Exists(vncSentinel));
            Assert.Equal(1, credentialCleanupCalls);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Cleanup_LockedManagedFiles_DoNotBlockRemainingCleanup()
    {
        var credentialCleanupCalls = 0;
        using var module = new StartupModule(
            getInstallerPath: () => null,
            startupCheckEnabled: () => false,
            dailyCheckEnabled: () => false,
            lifetimeToken: CancellationToken.None,
            subscribeSystemEvents: false,
            runLegacyLogSweep: () => { },
            cleanupTrackedRdpCredentials: () => credentialCleanupCalls++);
        var tempRoot = Directory.CreateTempSubdirectory("tc-startup-cleanup-").FullName;

        try
        {
            var rdpDir = Path.Combine(tempRoot, "rdp");
            var vncDir = Path.Combine(tempRoot, "vnc");
            Directory.CreateDirectory(rdpDir);
            Directory.CreateDirectory(vncDir);
            var lockedRdp = Path.Combine(rdpDir, "locked.rdp");
            var deletableRdp = Path.Combine(rdpDir, "deletable.rdp");
            var lockedVnc = Path.Combine(vncDir, "vnc-locked.vnc");
            var deletableVnc = Path.Combine(vncDir, "vnc-deletable.vnc");
            File.WriteAllText(lockedRdp, "locked");
            File.WriteAllText(deletableRdp, "delete");
            File.WriteAllText(lockedVnc, "locked");
            File.WriteAllText(deletableVnc, "delete");

            using var rdpLock = new FileStream(
                lockedRdp, FileMode.Open, FileAccess.Read, FileShare.None);
            using var vncLock = new FileStream(
                lockedVnc, FileMode.Open, FileAccess.Read, FileShare.None);

            module.Cleanup(
                localDataRootOverride: tempRoot,
                vncTempDirectoryOverride: vncDir);

            Assert.True(File.Exists(lockedRdp));
            Assert.False(File.Exists(deletableRdp));
            Assert.True(File.Exists(lockedVnc));
            Assert.False(File.Exists(deletableVnc));
            Assert.Equal(1, credentialCleanupCalls);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

}
