using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.NativeShell;

namespace TheConnectorApp.Tests.NativeShell;

internal sealed class ControlledShellSource : IShellSessionSource
{
    private readonly object _gate = new();
    private long _generation = 1;
    public event Action? ShellTransportInvalidated;
    internal bool Available = true;
    internal bool BlockWrites;
    internal bool FailWrites;
    internal bool FailOpen;
    internal Action? AfterOpen;
    internal ManualResetEventSlim? OpenGate;
    internal ManualResetEventSlim? CloseGate;
    internal int OpenCalls;
    internal readonly List<ControlledShellChannel> Channels = [];
    internal readonly TaskCompletionSource OpenEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool TryCaptureShellTransport(out ShellTransportCapture? capture)
    {
        lock (_gate)
        {
            var generation = _generation;
            capture = new(new(generation), (columns, rows) =>
            {
                Interlocked.Increment(ref OpenCalls);
                OpenEntered.TrySetResult();
                OpenGate?.Wait();
                if (FailOpen) throw new IOException("secret remote error");
                var channel = new ControlledShellChannel((columns, rows), BlockWrites, CloseGate) { FailWrites = FailWrites };
                lock (Channels) Channels.Add(channel);
                AfterOpen?.Invoke();
                return channel;
            }, action =>
            {
                lock (_gate)
                {
                    if (!Available || generation != _generation) return false;
                    action();
                    return true;
                }
            });
            return Available;
        }
    }

    internal void ReplaceTransport(bool notify = true)
    {
        lock (_gate) _generation++;
        if (notify) ShellTransportInvalidated?.Invoke();
    }
}

internal sealed class ControlledShellChannel((int, int) size, bool blockWrites, ManualResetEventSlim? closeGate)
    : Stream, IShellChannel
{
    private readonly BlockingCollection<byte[]> _incoming = new();
    private readonly MemoryStream _written = new();
    private readonly MemoryStream _buffered = new();
    private byte[]? _chunk;
    private int _offset;
    private int _activeOperation;
    private int _reads;
    private bool _readError;
    internal readonly ManualResetEventSlim ReleaseWrite = new(!blockWrites);
    internal readonly TaskCompletionSource WriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource CloseEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int DisposeCount;
    internal int WriteCalls;
    internal int FlushCalls;
    internal int OverlappingOperations;
    internal bool FailWrites;
    internal readonly ConcurrentQueue<(int, int)> Resizes = new();
    internal (int, int) InitialSize => size;
    public Stream Stream => this;
    internal string WrittenText { get { lock (_written) return Encoding.UTF8.GetString(_written.ToArray()); } }
    internal void Feed(byte[] bytes) => _incoming.Add(bytes);
    internal void Finish(bool error) { _readError = error; _incoming.CompleteAdding(); }
    internal async Task WaitForReads(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref _reads) < count) await Task.Delay(10, timeout.Token);
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_chunk is null || _offset == _chunk.Length)
        {
            if (!_incoming.TryTake(out _chunk, Timeout.Infinite))
            {
                if (_readError) throw new IOException("secret remote content");
                return 0;
            }
            _offset = 0;
        }
        int copied = Math.Min(count, _chunk.Length - _offset);
        Array.Copy(_chunk, _offset, buffer, offset, copied);
        _offset += copied;
        Interlocked.Increment(ref _reads);
        return copied;
    }
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (Interlocked.Increment(ref _activeOperation) != 1) Interlocked.Increment(ref OverlappingOperations);
        Interlocked.Increment(ref WriteCalls);
        WriteEntered.TrySetResult();
        ReleaseWrite.Wait();
        if (FailWrites) throw new IOException("secret remote write error");
        lock (_written) _buffered.Write(buffer, offset, count);
        Interlocked.Decrement(ref _activeOperation);
    }
    public override void Flush()
    {
        lock (_written)
        {
            Interlocked.Increment(ref FlushCalls);
            _buffered.Position = 0;
            _buffered.CopyTo(_written);
            _buffered.SetLength(0);
        }
    }
    public void Resize(int columns, int rows)
    {
        if (Interlocked.Increment(ref _activeOperation) != 1) Interlocked.Increment(ref OverlappingOperations);
        Resizes.Enqueue((columns, rows));
        Interlocked.Decrement(ref _activeOperation);
    }
    protected override void Dispose(bool disposing)
    {
        Interlocked.Increment(ref DisposeCount);
        CloseEntered.TrySetResult();
        closeGate?.Wait();
        ReleaseWrite.Set();
        _incoming.CompleteAdding();
        base.Dispose(disposing);
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
