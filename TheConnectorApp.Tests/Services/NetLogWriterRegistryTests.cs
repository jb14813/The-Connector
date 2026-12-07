using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class NetLogWriterRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"TheConnector-NetLogRegistry-{Guid.NewGuid():N}");

    [Fact]
    public void Shutdown_DrainsExistingWriterAndErrorTee_ThenPreventsReinitialization()
    {
        var registry = CreateRegistry();
        var trafficPath = Path.Combine(_root, "traffic.log");
        var errorsPath = Path.Combine(_root, "errors.log");
        try
        {
            var writer = Assert.IsType<NetLogWriter>(
                registry.Get(NetLogStreamKind.Traffic));
            writer.Enqueue(Record("before.shutdown", NetLogLevel.Error));

            registry.Shutdown();

            Assert.Contains("before.shutdown", File.ReadAllText(trafficPath));
            Assert.Contains("before.shutdown", File.ReadAllText(errorsPath));
            File.Delete(trafficPath);
            File.Delete(errorsPath);

            Assert.Null(registry.Get(NetLogStreamKind.Traffic));
            Assert.False(File.Exists(trafficPath));
        }
        finally
        {
            registry.Dispose();
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task GetAndEnqueue_RacingShutdown_NeverThrowsOrReinitializes()
    {
        var registry = CreateRegistry();
        var errors = new ConcurrentQueue<Exception>();
        const int producerCount = 8;
        const int progressThreshold = 500;
        var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int readyCount = 0;
        int attempts = 0;
        int keepRunning = 1;

        var producers = Enumerable.Range(0, producerCount).Select(worker => Task.Run(async () =>
        {
            if (Interlocked.Increment(ref readyCount) == producerCount)
                allReady.TrySetResult();
            await start.Task;

            int i = 0;
            while (Volatile.Read(ref keepRunning) != 0)
            {
                if (Interlocked.Increment(ref attempts) == progressThreshold)
                    progress.TrySetResult();
                try
                {
                    registry.Get(NetLogStreamKind.Traffic)?.Enqueue(
                        Record($"{worker}:{i++}"));
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                    return;
                }
            }
        })).ToArray();

        try
        {
            await allReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
            start.SetResult();
            await progress.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Run(registry.Shutdown).WaitAsync(TimeSpan.FromSeconds(5));
            Volatile.Write(ref keepRunning, 0);
            await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(errors);
            Assert.Null(registry.Get(NetLogStreamKind.Traffic));
            Assert.Null(registry.Get(NetLogStreamKind.Messages));
            Assert.Null(registry.Get(NetLogStreamKind.App));
            Assert.Null(registry.Get(NetLogStreamKind.Errors));

            Directory.Delete(_root, recursive: true);
            Assert.Null(registry.Get(NetLogStreamKind.Traffic));
            Assert.False(Directory.Exists(_root));
        }
        finally
        {
            start.TrySetResult();
            Volatile.Write(ref keepRunning, 0);
            registry.Dispose();
            try { await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary assertion or timeout */ }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyConfig_UpdatesRetentionBeforeOrAfterInitialization(
        bool applyBeforeInitialization)
    {
        var registry = CreateRegistry();
        var paths = new Dictionary<NetLogStreamKind, string>
        {
            [NetLogStreamKind.Traffic] = Path.Combine(_root, "traffic.log"),
            [NetLogStreamKind.Messages] = Path.Combine(_root, "messages.log"),
            [NetLogStreamKind.App] = Path.Combine(_root, "app.log"),
            [NetLogStreamKind.Errors] = Path.Combine(_root, "errors.log"),
        };

        try
        {
            foreach (var path in paths.Values)
                SeedOversizedLogWithThreeBackups(path);

            if (applyBeforeInitialization)
                registry.ApplyConfig(maxSizeBytes: 1, maxBackups: 1, errorBackups: 2);

            var writers = paths.Keys.ToDictionary(
                stream => stream,
                stream => Assert.IsType<NetLogWriter>(registry.Get(stream)));

            if (!applyBeforeInitialization)
                registry.ApplyConfig(maxSizeBytes: 1, maxBackups: 1, errorBackups: 2);

            foreach (var (stream, writer) in writers)
                writer.Enqueue(Record($"configured.{stream}"));

            registry.Dispose();

            Assert.Equal(1, CountBackups(paths[NetLogStreamKind.Traffic]));
            Assert.Equal(1, CountBackups(paths[NetLogStreamKind.Messages]));
            Assert.Equal(1, CountBackups(paths[NetLogStreamKind.App]));
            Assert.Equal(2, CountBackups(paths[NetLogStreamKind.Errors]));
            foreach (var (stream, path) in paths)
                Assert.Contains($"configured.{stream}", File.ReadAllText(path));
        }
        finally
        {
            registry.Dispose();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private NetLogWriterRegistry CreateRegistry() => new(
        trafficPath: Path.Combine(_root, "traffic.log"),
        messagesPath: Path.Combine(_root, "messages.log"),
        appPath: Path.Combine(_root, "app.log"),
        errorsPath: Path.Combine(_root, "errors.log"),
        maxSizeBytes: 10_000_000,
        maxBackups: 5,
        errorBackups: 5);

    private static void SeedOversizedLogWithThreeBackups(string logPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, "oversized hot log");
        File.SetLastWriteTimeUtc(logPath, DateTime.UtcNow);

        for (int index = 1; index <= 3; index++)
        {
            var backupPath = $"{logPath}.seed-{index}";
            File.WriteAllText(backupPath, $"seed backup {index}");
            File.SetLastWriteTimeUtc(backupPath, DateTime.UtcNow.AddDays(-index));
        }
    }

    private static int CountBackups(string logPath)
    {
        var fullLogPath = Path.GetFullPath(logPath);
        return Directory.EnumerateFiles(
                Path.GetDirectoryName(logPath)!,
                Path.GetFileName(logPath) + ".*")
            .Count(path => !string.Equals(
                Path.GetFullPath(path), fullLogPath, StringComparison.OrdinalIgnoreCase));
    }

    private static LogRecord Record(
        string message,
        NetLogLevel level = NetLogLevel.Info) => new()
    {
        Timestamp = DateTime.Now,
        Level = level,
        Category = NetLogCategory.App,
        Event = "registry.test",
        Message = message,
    };
}
