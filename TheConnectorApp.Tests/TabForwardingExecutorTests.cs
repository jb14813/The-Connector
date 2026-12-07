using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class TabForwardingExecutorTests
{
    // T1: started work runs on a dedicated (non-ThreadPool) thread.
    [Fact]
    public async Task RunForwardAsync_RunsOnNonThreadPoolThread()
    {
        using var exec = new TabForwardingExecutor(maxConcurrent: 4);
        bool? isPool = null;
        await exec.RunForwardAsync(
            () => isPool = Thread.CurrentThread.IsThreadPoolThread,
            CancellationToken.None);
        Assert.NotNull(isPool);
        Assert.False(isPool!.Value);
    }

    // T2+T3: concurrency of started work never exceeds the cap; extra forwards queue
    // (StartedCount == cap while more are submitted) and a queued waiter is not running.
    [Fact]
    public async Task RunForwardAsync_NeverExceedsCap_QueuesExtra()
    {
        const int cap = 2;
        using var exec = new TabForwardingExecutor(maxConcurrent: cap);
        using var release = new ManualResetEventSlim(false);
        using var capReached = new ManualResetEventSlim(false);
        int running = 0, maxObserved = 0;
        var gate = new object();

        Task Start() => exec.RunForwardAsync(() =>
        {
            lock (gate)
            {
                running++;
                if (running > maxObserved) maxObserved = running;
                if (running == cap) capReached.Set();
            }
            release.Wait();
            lock (gate) { running--; }
        }, CancellationToken.None);

        var tasks = Enumerable.Range(0, 5).Select(_ => Start()).ToArray();
        try
        {
            Assert.True(capReached.Wait(TimeSpan.FromSeconds(5)),
                "The first forwarding batch did not start within the timeout.");

            Assert.Equal(cap, exec.StartedCount);
            lock (gate) { Assert.True(maxObserved <= cap); }
        }
        finally
        {
            release.Set();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(maxObserved <= cap);
    }

    // T4: a token cancels a QUEUED waiter cleanly (no thread-abort of a running action).
    [Fact]
    public async Task RunForwardAsync_CancelsQueuedWaiter()
    {
        using var exec = new TabForwardingExecutor(maxConcurrent: 1);
        using var release = new ManualResetEventSlim(false);
        using var blockerStarted = new ManualResetEventSlim(false);
        var blocker = exec.RunForwardAsync(() =>
        {
            blockerStarted.Set();
            release.Wait();
        }, CancellationToken.None);
        try
        {
            Assert.True(blockerStarted.Wait(TimeSpan.FromSeconds(5)),
                "The blocking forward did not start within the timeout.");

            using var cts = new CancellationTokenSource();
            var queued = exec.RunForwardAsync(() => { }, cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
            await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // T5: teardown rejects new work, cancels waiters, and a late release does not throw.
    [Fact]
    public async Task Dispose_RejectsNewWork_CancelsWaiters_NoThrowOnLateRelease()
    {
        var exec = new TabForwardingExecutor(maxConcurrent: 1);
        using var release = new ManualResetEventSlim(false);
        using var runningStarted = new ManualResetEventSlim(false);
        var running = exec.RunForwardAsync(() =>
        {
            runningStarted.Set();
            release.Wait();
        }, CancellationToken.None);
        Task? queued = null;
        try
        {
            Assert.True(runningStarted.Wait(TimeSpan.FromSeconds(5)),
                "The running forward did not start within the timeout.");

            queued = exec.RunForwardAsync(() => { }, CancellationToken.None);

            exec.Dispose();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => queued.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                exec.RunForwardAsync(() => { }, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            exec.Dispose();
            release.Set();
            await running.WaitAsync(TimeSpan.FromSeconds(5));

            if (queued is not null)
            {
                try { await queued.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
        }
    }

    // T6: an already-cancelled token must NOT start a forward even when a permit is free
    // (the fast-path Wait(0) must honor cancellation and return the permit it took).
    [Fact]
    public async Task RunForwardAsync_AlreadyCancelledToken_DoesNotStart_EvenWhenPermitFree()
    {
        using var exec = new TabForwardingExecutor(maxConcurrent: 4);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        bool started = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => exec.RunForwardAsync(() => started = true, cts.Token));

        Assert.False(started);
        Assert.Equal(0, exec.StartedCount); // permit returned, not consumed
    }

    [Fact(Timeout = 10_000)]
    public async Task RunForwardStreamAsync_ReturnsReadyBeforeBindCompletes_OnSameDedicatedThread()
    {
        using var exec = new TabForwardingExecutor(maxConcurrent: 1);
        using var bindStarted = new ManualResetEventSlim(false);
        using var releaseBind = new ManualResetEventSlim(false);
        int openThreadId = 0;
        int bindThreadId = 0;
        bool? openIsThreadPool = null;
        bool? bindIsThreadPool = null;
        string? boundHandle = null;

        var operation = exec.RunForwardStreamAsync(
            open: () =>
            {
                openThreadId = Environment.CurrentManagedThreadId;
                openIsThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                return "stream-handle";
            },
            bind: handle =>
            {
                bindThreadId = Environment.CurrentManagedThreadId;
                bindIsThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                boundHandle = handle;
                bindStarted.Set();
                releaseBind.Wait();
            },
            CancellationToken.None);

        ForwardStream<string> stream = default;
        bool streamObserved = false;
        bool completionObserved = false;
        try
        {
            stream = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            streamObserved = true;

            Assert.Equal("stream-handle", stream.Ready);
            Assert.True(bindStarted.Wait(TimeSpan.FromSeconds(5)),
                "The stream bind did not start within the timeout.");
            Assert.False(stream.Completion.IsCompleted);
            Assert.Equal(1, exec.StartedCount);
            Assert.Equal("stream-handle", boundHandle);
            Assert.Equal(openThreadId, bindThreadId);
            Assert.False(openIsThreadPool);
            Assert.False(bindIsThreadPool);

            releaseBind.Set();
            await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            completionObserved = true;
            Assert.Equal(0, exec.StartedCount);
        }
        finally
        {
            releaseBind.Set();
            if (!completionObserved)
            {
                try
                {
                    if (!streamObserved)
                        stream = await operation.WaitAsync(TimeSpan.FromSeconds(5));
                    await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                    // Cleanup must not replace the test's original failure.
                }
            }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task RunForwardStreamAsync_OpenFailure_ReleasesPermit()
    {
        using var exec = new TabForwardingExecutor(maxConcurrent: 1);
        var expected = new InvalidOperationException("open failed");

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exec.RunForwardStreamAsync<object>(
                open: () => throw expected,
                bind: _ => throw new Xunit.Sdk.XunitException("Bind must not run when open fails."),
                CancellationToken.None));

        Assert.Same(expected, actual);
        Assert.Equal(0, exec.StartedCount);

        bool replacementRan = false;
        await exec.RunForwardAsync(() => replacementRan = true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(replacementRan);
    }

    [Fact(Timeout = 10_000)]
    public async Task RunForwardStreamAsync_BindFailure_FaultsCompletionAndReleasesPermit()
    {
        using var exec = new TabForwardingExecutor(maxConcurrent: 1);
        var expected = new InvalidOperationException("bind failed");

        var stream = await exec.RunForwardStreamAsync(
            open: () => "stream-handle",
            bind: _ => throw expected,
            CancellationToken.None);

        Assert.Equal("stream-handle", stream.Ready);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stream.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(expected, actual);
        Assert.Equal(0, exec.StartedCount);

        bool replacementRan = false;
        await exec.RunForwardAsync(() => replacementRan = true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(replacementRan);
    }
}
