using System;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Utilities;
using Xunit;

namespace TheConnectorApp.Tests;

public class AsyncManualResetEventTests
{
    [Fact(Timeout = 5_000)]
    public async Task Reset_WhileUnsignaled_PreservesExistingWaiter()
    {
        var signal = new AsyncManualResetEvent();
        var waiter = signal.WaitAsync();
        Assert.False(waiter.IsCompleted);

        signal.Reset();
        Assert.False(waiter.IsCompleted);

        signal.Set();
        await waiter.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(signal.IsSet);
    }

    [Fact(Timeout = 5_000)]
    public async Task WaitAsync_PreCanceled_ThrowsWithExactTokenWithoutConsumingSignal()
    {
        var signal = new AsyncManualResetEvent();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => signal.WaitAsync(cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(signal.IsSet);

        var liveWaiter = signal.WaitAsync();
        signal.Set();
        await liveWaiter.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact(Timeout = 5_000)]
    public async Task Set_ReleasesAllWaiters_AndResetStartsNewGeneration()
    {
        var signal = new AsyncManualResetEvent();
        var first = signal.WaitAsync();
        var second = signal.WaitAsync();

        signal.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(signal.IsSet);
        Assert.True(signal.WaitAsync().IsCompletedSuccessfully);

        signal.Reset();
        var nextGeneration = signal.WaitAsync();
        Assert.False(signal.IsSet);
        Assert.False(nextGeneration.IsCompleted);

        signal.Set();
        await nextGeneration.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
