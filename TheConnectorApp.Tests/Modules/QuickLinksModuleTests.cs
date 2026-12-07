using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using TheConnectorApp.Modules;
using TheConnectorApp.Services;

namespace TheConnectorApp.Tests.Modules;

public class QuickLinksModuleTests
{
    [Fact]
    public void AssistantState_MapsReadinessIndicatorsAndCredentials()
    {
        using var module = new QuickLinksModule(null);

        Assert.False(module.QbReady);
        Assert.False(module.ApReady);
        Assert.False(module.QbIndicatorHealthy);
        Assert.False(module.ApIndicatorHealthy);
        Assert.False(module.HasQbCreds);
        Assert.False(module.HasApCreds);

        var assistant = new FakeAssistantManager
        {
            QuickbaseButtonsEnabled = true,
            AssetPandaButtonsEnabled = false,
        };
        assistant.UpdateCredentials("", "", "ap-user", "ap-pass");
        module.InitializeAssistant(assistant);

        Assert.True(module.QbReady);
        Assert.False(module.ApReady);
        Assert.True(module.QbIndicatorHealthy);
        Assert.False(module.ApIndicatorHealthy);
        Assert.False(module.HasQbCreds);
        Assert.True(module.HasApCreds);

        assistant.QuickbaseButtonsEnabled = false;
        assistant.AssetPandaButtonsEnabled = true;
        assistant.UpdateCredentials("qb-user", "qb-pass", "", "");

        Assert.False(module.QbReady);
        Assert.True(module.ApReady);
        Assert.False(module.QbIndicatorHealthy);
        Assert.True(module.ApIndicatorHealthy);
        Assert.True(module.HasQbCreds);
        Assert.False(module.HasApCreds);
    }

    [Fact]
    public async Task LaunchQuickbase_NoAssistant_RaisesExactErrorOnce()
    {
        using var module = new QuickLinksModule(null);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.LaunchQuickbaseAsync("dpl", "N12345");

        Assert.Collection(
            messages,
            message => Assert.Equal(
                ("Assistant is not initialized.", "Assistant Error", true),
                message));
    }

    [Fact]
    public async Task LaunchAssetPanda_NoAssistant_RaisesExactErrorOnce()
    {
        using var module = new QuickLinksModule(null);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.LaunchAssetPandaAsync("N12345");

        Assert.Collection(
            messages,
            message => Assert.Equal(
                ("Assistant is not initialized.", "Assistant Error", true),
                message));
    }

    [Fact]
    public async Task LaunchFlightAware_NoAssistant_RaisesExactErrorOnce()
    {
        using var module = new QuickLinksModule(null);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.LaunchFlightAwareAsync("N12345");

        Assert.Collection(
            messages,
            message => Assert.Equal(
                ("Assistant is not initialized.", "Assistant Error", true),
                message));
    }

    [Theory(Timeout = 10_000)]
    [InlineData("", "")]
    [InlineData("qb-user", "")]
    [InlineData("", "qb-pass")]
    public async Task LaunchQuickbase_IncompleteCredentials_RaisesExactNoticeOnce(
        string qbUser,
        string qbPass)
    {
        using var module = new QuickLinksModule(null);
        module.InitializeAssistant(new AssistantManager(null));
        module.SetCredentials(qbUser, qbPass, "ap-user", "ap-pass");
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.LaunchQuickbaseAsync("dpl", "N12345");

        Assert.Collection(
            messages,
            message => Assert.Equal(
                ("Enter Quickbase credentials in the QB+AP page first.", "Credentials Required", false),
                message));
    }

    [Theory(Timeout = 10_000)]
    [InlineData("", "")]
    [InlineData("ap-user", "")]
    [InlineData("", "ap-pass")]
    public async Task LaunchAssetPanda_IncompleteCredentials_RaisesExactNoticeOnce(
        string apUser,
        string apPass)
    {
        using var module = new QuickLinksModule(null);
        module.InitializeAssistant(new AssistantManager(null));
        module.SetCredentials("qb-user", "qb-pass", apUser, apPass);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.LaunchAssetPandaAsync("N12345");

        Assert.Collection(
            messages,
            message => Assert.Equal(
                ("Enter AssetPanda credentials in the QB+AP page first.", "Credentials Required", false),
                message));
    }

    [Fact]
    public void IndicatorHealth_UsesStickyReadyState_WhenHiddenSessionIsNotInitialized()
    {
        using var module = new QuickLinksModule(null);
        using var assistant = new AssistantManager(null);
        assistant.UpdateCredentials("qb-user", "qb-pass", "", "");
        typeof(AssistantManager)
            .GetField("_qbInitialAuthDone", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(assistant, true);

        module.InitializeAssistant(assistant);

        Assert.True(module.QbReady);
        Assert.True(module.QbIndicatorHealthy);
    }

    [Fact]
    public void InitializeAssistant_ReplacesOwnedManagerWithoutStaleSubscription()
    {
        using var module = new QuickLinksModule(null);
        var first = new FakeAssistantManager();
        var second = new FakeAssistantManager();
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        module.InitializeAssistant(first);
        first.RaiseSessionStateChanged();
        module.InitializeAssistant(second);
        first.RaiseSessionStateChanged();
        second.RaiseSessionStateChanged();

        Assert.Equal(2, statusChanges);
        Assert.Equal(1, first.DisposeCalls);
        Assert.Equal(0, second.DisposeCalls);

        module.Dispose();
        Assert.Equal(1, second.DisposeCalls);
    }

    [Fact]
    public void InitializeAssistant_AfterDispose_RejectsWithoutTakingOwnership()
    {
        var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;
        module.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            module.InitializeAssistant(assistant));
        assistant.RaiseSessionStateChanged();

        Assert.Equal(0, assistant.DisposeCalls);
        Assert.Equal(0, statusChanges);
        assistant.Dispose();
    }

    [Fact]
    public async Task WarmUp_WithCredentials_InitializesPushesAndEnsuresInOrder()
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "ap-user", "ap-pass");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        await module.WarmUpAsync();

        Assert.Equal(
            ["initialize", "credentials:qb-user:qb-pass:ap-user:ap-pass", "ensure"],
            assistant.Events);
        Assert.Equal(2, statusChanges);
    }

    [Fact]
    public async Task WarmUp_WithoutCredentials_SkipsEnsure()
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);

        await module.WarmUpAsync();

        Assert.Equal(["initialize", "credentials::::"], assistant.Events);
    }

    [Fact(Timeout = 10_000)]
    public async Task WarmUp_DisposedDuringInitialize_DoesNotContinueOrRaiseStatus()
    {
        var module = new QuickLinksModule(null);
        var initializeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new FakeAssistantManager
        {
            InitializeHandler = async () =>
            {
                initializeEntered.TrySetResult();
                await releaseInitialize.Task;
            },
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        var warmUp = module.WarmUpAsync();
        try
        {
            await initializeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            module.Dispose();
            releaseInitialize.TrySetResult();
            await warmUp.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(["initialize"], assistant.Events);
            Assert.Equal(0, statusChanges);
            Assert.Equal(1, assistant.DisposeCalls);
        }
        finally
        {
            releaseInitialize.TrySetResult();
            try { await warmUp.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            module.Dispose();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task WarmUp_DisposedDuringEnsure_DoesNotRaiseFinalStatus()
    {
        var module = new QuickLinksModule(null);
        var ensureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new FakeAssistantManager
        {
            EnsureSessionsHandler = async () =>
            {
                ensureEntered.TrySetResult();
                await releaseEnsure.Task;
            },
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        var warmUp = module.WarmUpAsync();
        try
        {
            await ensureEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, statusChanges);

            module.Dispose();
            releaseEnsure.TrySetResult();
            await warmUp.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(
                ["initialize", "credentials:qb-user:qb-pass::", "ensure"],
                assistant.Events);
            Assert.Equal(1, statusChanges);
            Assert.Equal(1, assistant.DisposeCalls);
        }
        finally
        {
            releaseEnsure.TrySetResult();
            try { await warmUp.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            module.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReinitializeSessions_UsesCredentialPresenceToControlEnsure(
        bool hasCredentials)
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);
        if (hasCredentials)
            module.SetCredentials("qb-user", "qb-pass", "", "");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        await module.ReinitializeSessionsAsync();

        Assert.Equal(
            hasCredentials
                ? ["credentials:qb-user:qb-pass::", "ensure"]
                : ["credentials::::"],
            assistant.Events);
        Assert.Equal(1, statusChanges);
    }

    [Fact(Timeout = 10_000)]
    public async Task ReinitializeSessions_DisposedDuringEnsure_DoesNotRaiseStatus()
    {
        var module = new QuickLinksModule(null);
        var ensureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new FakeAssistantManager
        {
            EnsureSessionsHandler = async () =>
            {
                ensureEntered.TrySetResult();
                await releaseEnsure.Task;
            },
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        var reinitialize = module.ReinitializeSessionsAsync();
        try
        {
            await ensureEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            module.Dispose();
            releaseEnsure.TrySetResult();
            await reinitialize.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(
                ["credentials:qb-user:qb-pass::", "ensure"],
                assistant.Events);
            Assert.Equal(0, statusChanges);
            Assert.Equal(1, assistant.DisposeCalls);
        }
        finally
        {
            releaseEnsure.TrySetResult();
            try { await reinitialize.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            module.Dispose();
        }
    }

    [Fact]
    public async Task ReinitializeSessions_StatusQueuedBeforeDispose_DoesNotRunAfterDispose()
    {
        var syncContext = new QueuedSynchronizationContext();
        var module = new QuickLinksModule(syncContext);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        await module.ReinitializeSessionsAsync();
        Assert.Equal(0, statusChanges);
        Assert.Equal(1, syncContext.PendingCount);

        module.Dispose();
        syncContext.Drain();

        Assert.Equal(0, statusChanges);
        Assert.Equal(1, assistant.DisposeCalls);
    }

    [Fact]
    public async Task ReinitializeSessions_ManagerStatusQueuedBeforeDispose_DoesNotRunAfterDispose()
    {
        var syncContext = new QueuedSynchronizationContext();
        var module = new QuickLinksModule(syncContext);
        var assistant = new FakeAssistantManager();
        assistant.EnsureSessionsHandler = () =>
        {
            assistant.RaiseSessionStateChanged();
            return Task.CompletedTask;
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int statusChanges = 0;
        module.SessionStatusChanged += () => statusChanges++;

        await module.ReinitializeSessionsAsync();
        Assert.Equal(0, statusChanges);
        Assert.Equal(2, syncContext.PendingCount);

        module.Dispose();
        syncContext.Drain();

        Assert.Equal(0, statusChanges);
        Assert.Equal(1, assistant.DisposeCalls);
    }

    [Fact]
    public async Task LaunchQuickbase_ForwardsCredentialsAndArgumentsWithBusyLifecycle()
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "ap-user", "ap-pass");
        var busyStates = new List<bool>();
        int statusChanges = 0;
        module.BusyChanged += () => busyStates.Add(module.IsBusy);
        module.SessionStatusChanged += () => statusChanges++;

        await module.LaunchQuickbaseAsync("aircraft", "N12345");

        Assert.Equal(
            ["credentials:qb-user:qb-pass:ap-user:ap-pass", "quickbase:aircraft:N12345"],
            assistant.Events);
        Assert.Equal([true, false], busyStates);
        Assert.Equal(1, statusChanges);
        Assert.False(module.IsBusy);
    }

    [Fact]
    public async Task LaunchAssetPanda_ForwardsTailAndAssetItems()
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "ap-user", "ap-pass");

        await module.LaunchAssetPandaAsync("N23456", assetItems: true);

        Assert.Equal(
            ["credentials:qb-user:qb-pass:ap-user:ap-pass", "asset:N23456:True"],
            assistant.Events);
    }

    [Fact]
    public async Task LaunchFlightAware_DoesNotRequireCredentials()
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager();
        module.InitializeAssistant(assistant);

        await module.LaunchFlightAwareAsync("N34567");

        Assert.Equal(["flight:N34567"], assistant.Events);
    }

    [Fact(Timeout = 10_000)]
    public async Task LaunchWhileBusy_SkipsSecondLaunchAndRestoresBusyState()
    {
        using var module = new QuickLinksModule(null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new FakeAssistantManager
        {
            OpenQuickbaseHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            },
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        var busyStates = new List<bool>();
        module.BusyChanged += () => busyStates.Add(module.IsBusy);

        var first = module.LaunchQuickbaseAsync("first", "N1");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await module.LaunchQuickbaseAsync("second", "N2");

            Assert.True(module.IsBusy);
            Assert.Equal(1, assistant.QuickbaseCalls);

            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(module.IsBusy);
            Assert.Equal([true, false], busyStates);
        }
        finally
        {
            release.TrySetResult();
            try { await first.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    [Fact]
    public async Task LaunchFailure_RaisesExactErrorAndRestoresBusyState()
    {
        using var module = new QuickLinksModule(null);
        var assistant = new FakeAssistantManager
        {
            OpenQuickbaseHandler = (_, _) =>
                Task.FromException(new InvalidOperationException("synthetic launch failure")),
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        await module.LaunchQuickbaseAsync("aircraft", "N12345");

        Assert.Equal(
            ("synthetic launch failure", "Assistant Error", true),
            Assert.Single(messages));
        Assert.False(module.IsBusy);
    }

    [Fact(Timeout = 10_000)]
    public async Task LaunchDisposedWhilePending_DoesNotDeliverQueuedLifecycleEvents()
    {
        var syncContext = new QueuedSynchronizationContext();
        var module = new QuickLinksModule(syncContext);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new FakeAssistantManager
        {
            OpenQuickbaseHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            },
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int busyChanges = 0;
        int statusChanges = 0;
        module.BusyChanged += () => busyChanges++;
        module.SessionStatusChanged += () => statusChanges++;

        var launch = module.LaunchQuickbaseAsync("aircraft", "N12345");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, syncContext.PendingCount);

            module.Dispose();
            release.TrySetResult();
            await launch.WaitAsync(TimeSpan.FromSeconds(3));
            syncContext.Drain();

            Assert.Equal(0, busyChanges);
            Assert.Equal(0, statusChanges);
            Assert.Equal(1, assistant.DisposeCalls);
        }
        finally
        {
            release.TrySetResult();
            try { await launch.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            module.Dispose();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task LaunchFaultsAfterDispose_DoesNotRequestErrorMessage()
    {
        var module = new QuickLinksModule(null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new FakeAssistantManager
        {
            OpenQuickbaseHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                throw new InvalidOperationException("late synthetic failure");
            },
        };
        module.InitializeAssistant(assistant);
        module.SetCredentials("qb-user", "qb-pass", "", "");
        int messages = 0;
        module.MessageRequested += (_, _, _) => messages++;

        var launch = module.LaunchQuickbaseAsync("aircraft", "N12345");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            module.Dispose();
            release.TrySetResult();
            await launch.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(0, messages);
            Assert.Equal(1, assistant.DisposeCalls);
        }
        finally
        {
            release.TrySetResult();
            try { await launch.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            module.Dispose();
        }
    }

    private sealed class FakeAssistantManager : IAssistantManager
    {
        public List<string> Events { get; } = new();
        public int DisposeCalls { get; private set; }
        public int QuickbaseCalls { get; private set; }
        public bool QuickbaseButtonsEnabled { get; set; }
        public bool AssetPandaButtonsEnabled { get; set; }
        public bool HasQuickbaseCreds { get; private set; }
        public bool HasAssetCreds { get; private set; }

        public Func<string, string, Task> OpenQuickbaseHandler { get; set; } =
            (_, _) => Task.CompletedTask;

        public Func<Task> EnsureSessionsHandler { get; set; } =
            () => Task.CompletedTask;

        public Func<Task> InitializeHandler { get; set; } =
            () => Task.CompletedTask;

        public event Action? SessionStateChanged;

        public void RaiseSessionStateChanged() => SessionStateChanged?.Invoke();

        public void UpdateCredentials(string qbUser, string qbPass, string apUser, string apPass)
        {
            Events.Add($"credentials:{qbUser}:{qbPass}:{apUser}:{apPass}");
            HasQuickbaseCreds = !string.IsNullOrWhiteSpace(qbUser) &&
                !string.IsNullOrWhiteSpace(qbPass);
            HasAssetCreds = !string.IsNullOrWhiteSpace(apUser) &&
                !string.IsNullOrWhiteSpace(apPass);
        }

        public Task InitializeAsync()
        {
            Events.Add("initialize");
            return InitializeHandler();
        }

        public Task EnsureSessionsAsync()
        {
            Events.Add("ensure");
            return EnsureSessionsHandler();
        }

        public Task OpenQuickbaseAsync(string tableKey, string tail)
        {
            QuickbaseCalls++;
            Events.Add($"quickbase:{tableKey}:{tail}");
            return OpenQuickbaseHandler(tableKey, tail);
        }

        public Task OpenAssetPandaAsync(string tail, bool assetItems = false)
        {
            Events.Add($"asset:{tail}:{assetItems}");
            return Task.CompletedTask;
        }

        public Task OpenFlightAwareAsync(string tail)
        {
            Events.Add($"flight:{tail}");
            return Task.CompletedTask;
        }

        public void Dispose() => DisposeCalls++;
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _callbacks = new();

        public int PendingCount => _callbacks.Count;

        public override void Post(SendOrPostCallback d, object? state) =>
            _callbacks.Enqueue((d, state));

        public void Drain()
        {
            while (_callbacks.TryDequeue(out var item))
                item.Callback(item.State);
        }
    }
}
