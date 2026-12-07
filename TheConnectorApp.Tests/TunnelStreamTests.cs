// TheConnectorApp.Tests/TunnelStreamTests.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class TunnelStreamTests
{
    private static TunnelStream CreateTestStream(Stream? stream = null, Task? completion = null)
    {
        return TunnelStream.CreateForTest(
            stream ?? new MemoryStream(),
            completion ?? Task.CompletedTask);
    }

    [Fact]
    public void Stream_IsReadableAndWritable()
    {
        var ms = new MemoryStream();
        using var ts = CreateTestStream(ms);
        Assert.True(ts.Stream.CanRead);
        Assert.True(ts.Stream.CanWrite);
    }

    [Fact]
    public async Task Completion_FiresWhenTaskCompletes()
    {
        var tcs = new TaskCompletionSource();
        using var ts = CreateTestStream(completion: tcs.Task);
        Assert.False(ts.Completion.IsCompleted);
        tcs.SetResult();
        await ts.Completion;
        Assert.True(ts.Completion.IsCompleted);
    }

    [Fact]
    public async Task DisposeAsync_ClosesStream()
    {
        var ms = new MemoryStream();
        var ts = CreateTestStream(ms);
        await ts.DisposeAsync();
        Assert.False(ms.CanRead);
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var ts = CreateTestStream();
        await ts.DisposeAsync();
        await ts.DisposeAsync();
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var ts = CreateTestStream();
        ts.Dispose();
        ts.Dispose();
    }

    [Fact]
    public async Task DisposeAsync_ClosesStreamThenDisposesEveryResource_ExactlyOnce()
    {
        var stream = new MemoryStream();
        var calls = new List<string>();
        var first = new TrackingResource(
            onDisposeAsync: () =>
            {
                Assert.False(stream.CanRead);
                calls.Add("first");
                throw new InvalidOperationException("expected cleanup failure");
            });
        var second = new TrackingResource(
            onDisposeAsync: () =>
            {
                Assert.False(stream.CanRead);
                calls.Add("second");
            });
        var ts = new TunnelStream(stream, Task.CompletedTask, [first, second]);

        await ts.DisposeAsync();
        await ts.DisposeAsync();
        ts.Dispose();

        Assert.Equal(["first", "second"], calls);
        Assert.Equal(1, first.AsyncDisposeCalls);
        Assert.Equal(1, second.AsyncDisposeCalls);
        Assert.Equal(0, first.DisposeCalls);
        Assert.Equal(0, second.DisposeCalls);
    }

    [Fact]
    public async Task Dispose_ClosesStreamThenDisposesEverySynchronousResource_ExactlyOnce()
    {
        var stream = new MemoryStream();
        var calls = new List<string>();
        var first = new TrackingResource(
            onDispose: () =>
            {
                Assert.False(stream.CanRead);
                calls.Add("first");
                throw new InvalidOperationException("expected cleanup failure");
            });
        var second = new TrackingResource(
            onDispose: () =>
            {
                Assert.False(stream.CanRead);
                calls.Add("second");
            });
        var ts = new TunnelStream(stream, Task.CompletedTask, [first, second]);

        ts.Dispose();
        ts.Dispose();
        await ts.DisposeAsync();

        Assert.Equal(["first", "second"], calls);
        Assert.Equal(1, first.DisposeCalls);
        Assert.Equal(1, second.DisposeCalls);
        Assert.Equal(0, first.AsyncDisposeCalls);
        Assert.Equal(0, second.AsyncDisposeCalls);
    }

    private sealed class TrackingResource : IAsyncDisposable, IDisposable
    {
        private readonly Action? _onDispose;
        private readonly Action? _onDisposeAsync;

        public TrackingResource(Action? onDispose = null, Action? onDisposeAsync = null)
        {
            _onDispose = onDispose;
            _onDisposeAsync = onDisposeAsync;
        }

        public int DisposeCalls { get; private set; }
        public int AsyncDisposeCalls { get; private set; }

        public void Dispose()
        {
            DisposeCalls++;
            _onDispose?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            AsyncDisposeCalls++;
            _onDisposeAsync?.Invoke();
            return ValueTask.CompletedTask;
        }
    }
}
