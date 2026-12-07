using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class AssistantManagerLifecycleTests
{
    [Fact(Timeout = 10_000)]
    public async Task RunOnUiAsync_DisposeBeforeQueuedCallback_SuppressesAction()
    {
        var syncContext = new QueuedSynchronizationContext();
        using var manager = new AssistantManager(syncContext);
        var calls = 0;

        var queued = manager.RunOnUiAsyncForTest(() =>
        {
            calls++;
            return Task.CompletedTask;
        });
        Assert.Equal(1, syncContext.PendingCount);

        manager.Dispose();
        syncContext.Drain();

        await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, calls);

        syncContext.Drain();
    }

    [Fact(Timeout = 10_000)]
    public async Task EnsureSessionsAsync_DisposeDuringEnvironmentCreation_DoesNotCreateSessions()
    {
        var environmentEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnvironment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new AssistantManager(null, async () =>
        {
            environmentEntered.TrySetResult();
            await releaseEnvironment.Task;
        });

        Task? warmup = null;
        try
        {
            warmup = manager.EnsureSessionsAsync();
            await environmentEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            manager.Dispose();
            releaseEnvironment.TrySetResult();
            await warmup.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(GetSession(manager, "_qbSession"));
            Assert.Null(GetSession(manager, "_apSession"));
        }
        finally
        {
            releaseEnvironment.TrySetResult();
            if (warmup is not null)
            {
                await warmup.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static object? GetSession(AssistantManager manager, string fieldName) =>
        typeof(AssistantManager)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager);

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _callbacks = new();

        public int PendingCount => _callbacks.Count;

        public override void Post(SendOrPostCallback d, object? state) =>
            _callbacks.Enqueue((d, state));

        public void Drain()
        {
            while (_callbacks.Count > 0)
            {
                var (callback, state) = _callbacks.Dequeue();
                callback(state);
            }
        }
    }
}
