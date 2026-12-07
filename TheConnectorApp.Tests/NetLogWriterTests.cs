using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class NetLogWriterTests : IDisposable
{
    private readonly string _dir;
    private readonly string _logPath;

    public NetLogWriterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(),
            "NetLogWriterTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _logPath = Path.Combine(_dir, "test.log");
    }

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Enqueue_SingleRecord_WrittenToFile()
    {
        using var writer = new NetLogWriter(_logPath, ndjson: false,
            maxSizeBytes: 10_000_000, maxBackups: 5);

        writer.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Info,
            Category = NetLogCategory.Ssh,
            Tab = "a3f9",
            Event = "connect.ok",
            Message = "hello",
        });

        // Dispose drains the queue.
        writer.Dispose();

        var content = File.ReadAllText(_logPath);
        Assert.Contains("connect.ok", content);
        Assert.Contains("a3f9", content);
        Assert.Contains("hello", content);
        Assert.Contains("[INFO", content);
        Assert.Contains("[ssh", content);
    }

    [Fact]
    public void Enqueue_NdjsonMode_ProducesValidJsonLines()
    {
        using var writer = new NetLogWriter(_logPath, ndjson: true,
            maxSizeBytes: 10_000_000, maxBackups: 5);

        writer.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Info,
            Category = NetLogCategory.Tunnel,
            Tab = "a3f9",
            Event = "bind",
        });

        writer.Dispose();

        var lines = File.ReadAllLines(_logPath);
        Assert.Single(lines);
        // Must start with { and end with } — one JSON object per line.
        Assert.StartsWith("{", lines[0]);
        Assert.EndsWith("}", lines[0]);
        // Doc must include the known keys.
        Assert.Contains("\"cat\":\"tunnel\"", lines[0]);
        Assert.Contains("\"evt\":\"bind\"", lines[0]);
        Assert.Contains("\"tab\":\"a3f9\"", lines[0]);
    }

    [Fact]
    public void OnError_FiredForErrorRecords_NotForInfo()
    {
        using var writer = new NetLogWriter(_logPath, ndjson: false,
            maxSizeBytes: 10_000_000, maxBackups: 5);

        int errorCount = 0;
        writer.OnError += _ => Interlocked.Increment(ref errorCount);

        writer.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Info,
            Category = NetLogCategory.Ssh,
            Event = "info.evt",
        });
        writer.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Error,
            Category = NetLogCategory.Ssh,
            Event = "err.evt",
        });
        writer.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Warn,
            Category = NetLogCategory.Ssh,
            Event = "warn.evt",
        });

        writer.Dispose();

        Assert.Equal(1, errorCount);
    }

    [Fact]
    public void Enqueue_AfterDispose_Ignored_DoesNotThrow()
    {
        var writer = new NetLogWriter(_logPath, ndjson: false,
            maxSizeBytes: 10_000_000, maxBackups: 5);
        writer.Dispose();

        var ex = Record.Exception(() => writer.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Info,
            Category = NetLogCategory.Ssh,
            Event = "after.dispose",
        }));
        Assert.Null(ex);
    }

    [Fact(Timeout = 15_000)]
    public async Task Enqueue_FullQueue_DropsWithoutBlockingCaller()
    {
        using var workerBlocked = new ManualResetEventSlim(false);
        using var releaseWorker = new ManualResetEventSlim(false);
        using var writer = new NetLogWriter(_logPath, ndjson: false,
            maxSizeBytes: 10_000_000, maxBackups: 5);
        writer.OnError += _ =>
        {
            workerBlocked.Set();
            releaseWorker.Wait(TimeSpan.FromSeconds(5));
        };

        Task? producer = null;
        var producerObserved = false;
        try
        {
            writer.Enqueue(new LogRecord
            {
                Timestamp = DateTime.Now,
                Level = NetLogLevel.Error,
                Category = NetLogCategory.Ipc,
                Event = "block.worker",
            });
            Assert.True(workerBlocked.Wait(TimeSpan.FromSeconds(3)));

            producer = Task.Run(() =>
            {
                for (int i = 0; i < 10_001; i++)
                {
                    writer.Enqueue(new LogRecord
                    {
                        Timestamp = DateTime.Now,
                        Level = NetLogLevel.Info,
                        Category = NetLogCategory.Ipc,
                        Event = "burst",
                        Message = $"record {i}",
                    });
                }
            });
            await producer.WaitAsync(TimeSpan.FromSeconds(3));
            producerObserved = true;
            Assert.False(releaseWorker.IsSet);
        }
        finally
        {
            releaseWorker.Set();
            if (producer is not null && !producerObserved)
            {
                try { await producer.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    [Fact]
    public void Dispose_DrainsPendingRecords()
    {
        var writer = new NetLogWriter(_logPath, ndjson: false,
            maxSizeBytes: 10_000_000, maxBackups: 5);

        for (int i = 0; i < 100; i++)
        {
            writer.Enqueue(new LogRecord
            {
                Timestamp = DateTime.Now,
                Level = NetLogLevel.Info,
                Category = NetLogCategory.Ssh,
                Event = "drain",
                Message = $"r{i}",
            });
        }

        writer.Dispose();

        // After dispose, all enqueued records should be flushed to disk.
        var lines = File.ReadAllLines(_logPath);
        Assert.Equal(100, lines.Length);
    }

    [Fact(Timeout = 15_000)]
    public async Task Enqueue_RacingDispose_NeverThrows()
    {
        var writer = new NetLogWriter(_logPath, ndjson: false,
            maxSizeBytes: 10_000_000, maxBackups: 5);
        var errors = new ConcurrentQueue<Exception>();
        const int producerCount = 16;
        const int progressThreshold = 1_000;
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
                    writer.Enqueue(new LogRecord
                    {
                        Timestamp = DateTime.Now,
                        Level = NetLogLevel.Info,
                        Category = NetLogCategory.App,
                        Event = "dispose.race",
                        Message = $"{worker}:{i}",
                    });
                    i++;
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
            await Task.Run(writer.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
            Volatile.Write(ref keepRunning, 0);
            await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(Volatile.Read(ref attempts) >= progressThreshold);
            Assert.Empty(errors);
        }
        finally
        {
            start.TrySetResult();
            Volatile.Write(ref keepRunning, 0);
            writer.Dispose();
            try { await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary assertion or timeout */ }
        }
    }

}
