using System.Collections.Concurrent;

namespace TheConnectorApp.Services;

/// <summary>
/// Per-stream background log writer. Owns one log file (e.g. network_traffic.log)
/// and a background thread that drains records from a BlockingCollection into
/// the file. Non-blocking from the producer side — Enqueue returns immediately.
///
/// Rotation is checked on each drained record via <see cref="LogRotator.CheckAndRoll"/>.
/// Error-level records trigger an immediate flush so a crash doesn't lose the
/// last line. Info/Warn records are flushed in batches for throughput.
///
/// Shutdown drains the queue with a 2s timeout and disposes the stream.
/// </summary>
internal sealed class NetLogWriter : IDisposable
{
    private readonly string _logPath;
    private readonly bool _ndjson;
    private readonly BlockingCollection<LogRecord> _queue = new(boundedCapacity: 10_000);
    private readonly Thread _worker;
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _maxSizeBytes;
    private volatile int _maxBackups;
    private DateTime _lastWriteDate = DateTime.MinValue;
    private int _disposed;

    /// <summary>Raised synchronously on the writer thread for every Error-level
    /// record. The NetLog tee uses this to duplicate Error records into errors.log.</summary>
    public event Action<LogRecord>? OnError;

    public NetLogWriter(string logPath, bool ndjson, long maxSizeBytes, int maxBackups)
    {
        _logPath = logPath;
        _ndjson = ndjson;
        _maxSizeBytes = maxSizeBytes;
        _maxBackups = maxBackups;

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = $"NetLogWriter:{Path.GetFileName(logPath)}",
        };
        _worker.Start();
    }

    /// <summary>Apply new retention caps. Takes effect on the next rotation check.</summary>
    public void ApplyConfig(long maxSizeBytes, int maxBackups)
    {
        Volatile.Write(ref _maxSizeBytes, maxSizeBytes);
        _maxBackups = maxBackups;
    }

    /// <summary>
    /// Enqueue a record for async write. Never blocks — if the queue is full
    /// (producer overwhelming writer), the record is dropped silently rather
    /// than stalling the caller. Queue is capped at 10k records which at
    /// ~200 bytes/record is ~2 MB of buffering — plenty for a transient stall.
    /// </summary>
    public void Enqueue(LogRecord record)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _queue.TryAdd(record); }
        catch (ObjectDisposedException)
        {
            // A concurrent Dispose already released the queue.
        }
        catch (InvalidOperationException)
        {
            // Dispose completed additions after the optimistic state check.
            // Logging must never surface a shutdown race to application code.
        }
    }

    private void WorkerLoop()
    {
        try
        {
            foreach (var record in _queue.GetConsumingEnumerable(_shutdownCts.Token))
            {
                try { WriteOne(record); }
                catch { /* never throw from the writer thread */ }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch
        {
            // Unexpected — swallow. The logger must never crash the app.
        }
    }

    private void WriteOne(LogRecord record)
    {
        try
        {
            var dir = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            if (LogRotator.CheckAndRoll(_logPath, Volatile.Read(ref _maxSizeBytes), _maxBackups, _lastWriteDate))
            {
                // After a roll, the hot file is fresh — reset the date cursor.
                _lastWriteDate = DateTime.MinValue;
            }

            var line = _ndjson ? record.ToNdjson() : record.ToTaggedText();
            File.AppendAllText(_logPath, line + Environment.NewLine);
            _lastWriteDate = record.Timestamp.Date;

            if (record.Level == NetLogLevel.Error)
            {
                OnError?.Invoke(record);
            }
        }
        catch
        {
            // I/O failure (locked file, full disk) — drop the record.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _queue.CompleteAdding();

        // Give the worker up to 2s to drain remaining records.
        if (!_worker.Join(TimeSpan.FromSeconds(2)))
        {
            // Worker is stuck — cancel and move on. Any records still in the
            // queue are lost; the alternative is hanging app shutdown.
            _shutdownCts.Cancel();
            _worker.Join(TimeSpan.FromSeconds(1));
        }

        _queue.Dispose();
        _shutdownCts.Dispose();
    }
}
