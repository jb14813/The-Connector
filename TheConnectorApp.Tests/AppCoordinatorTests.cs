// TheConnectorApp.Tests/AppCoordinatorTests.cs
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class AppCoordinatorTests
{
    [Fact]
    public void PublishSnapshot_RaisesStateChanged()
    {
        using var coordinator = new AppCoordinator();
        AppState? received = null;
        coordinator.StateChanged += snapshot => received = snapshot;

        Assert.Equal(ConnectionPhase.Idle, coordinator.CurrentPhase);
        coordinator.PublishSnapshot();

        Assert.NotNull(received);
        Assert.Equal(ConnectionPhase.Idle, received!.Phase);
        Assert.False(received.HasTailSelected);
    }

    [Fact]
    public void TransitionTo_ChangesPhaseAndPublishes()
    {
        using var coordinator = new AppCoordinator();
        AppState? received = null;
        coordinator.StateChanged += snapshot => received = snapshot;

        coordinator.TransitionTo(ConnectionPhase.Pinging);

        Assert.Equal(ConnectionPhase.Pinging, coordinator.CurrentPhase);
        Assert.NotNull(received);
        Assert.Equal(ConnectionPhase.Pinging, received!.Phase);
    }

    [Fact]
    public void TransitionTo_RaisesPhaseTransitioned()
    {
        using var coordinator = new AppCoordinator();
        ConnectionPhase? fromPhase = null;
        ConnectionPhase? toPhase = null;
        coordinator.PhaseTransitioned += (from, to) => { fromPhase = from; toPhase = to; };

        coordinator.TransitionTo(ConnectionPhase.Pinging);

        Assert.Equal(ConnectionPhase.Idle, fromPhase);
        Assert.Equal(ConnectionPhase.Pinging, toPhase);
    }

    [Fact]
    public void TransitionTo_SamePhase_NoEvent()
    {
        using var coordinator = new AppCoordinator();
        int transitionCount = 0;
        coordinator.PhaseTransitioned += (_, _) => transitionCount++;

        coordinator.TransitionTo(ConnectionPhase.Idle); // same as initial

        Assert.Equal(0, transitionCount);
    }

    [Fact]
    public void OnTailChanged_WithTail_SetsHasTailSelected()
    {
        using var coordinator = new AppCoordinator();
        AppState? received = null;
        coordinator.StateChanged += snapshot => received = snapshot;

        coordinator.OnTailChanged(isWindowsTail: false, targetIp: null);

        Assert.NotNull(received);
        Assert.True(received!.HasTailSelected);
    }

    [Fact]
    public void OnTailCleared_SetsHasTailSelectedFalse()
    {
        using var coordinator = new AppCoordinator();
        coordinator.OnTailChanged(isWindowsTail: false, targetIp: null);

        AppState? received = null;
        coordinator.StateChanged += snapshot => received = snapshot;
        coordinator.OnTailCleared();

        Assert.NotNull(received);
        Assert.False(received!.HasTailSelected);
        Assert.Equal(ConnectionPhase.Idle, received.Phase);
    }

    [Fact]
    public void Shutdown_CancelsLifetimeToken()
    {
        using var coordinator = new AppCoordinator();
        var token = coordinator.LifetimeToken;

        coordinator.Shutdown();

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void Dispose_CancelsLifetimeToken()
    {
        var coordinator = new AppCoordinator();
        var token = coordinator.LifetimeToken;

        coordinator.Dispose();

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void OnTailChanged_WithIp_StoresTarget()
    {
        using var coordinator = new AppCoordinator();
        AppState? received = null;
        coordinator.StateChanged += snapshot => received = snapshot;

        coordinator.OnTailChanged(isWindowsTail: false, targetIp: "10.0.0.1");

        Assert.NotNull(received);
        Assert.True(received!.HasTailSelected);
        Assert.False(received.IsWindowsTail);
    }

    [Fact]
    public void OnTailChanged_FromConnected_TransitionsToIdleWithNewTailState()
    {
        using var coordinator = new AppCoordinator();
        coordinator.TransitionTo(ConnectionPhase.Connecting);
        coordinator.TransitionTo(ConnectionPhase.Connected);
        var transitions = new List<(ConnectionPhase From, ConnectionPhase To)>();
        var snapshots = new List<AppState>();
        coordinator.PhaseTransitioned += (from, to) => transitions.Add((from, to));
        coordinator.StateChanged += snapshots.Add;

        coordinator.OnTailChanged(isWindowsTail: true, targetIp: "10.0.0.2");

        Assert.Equal(ConnectionPhase.Idle, coordinator.CurrentPhase);
        Assert.Equal(
            new[] { (ConnectionPhase.Connected, ConnectionPhase.Idle) },
            transitions);
        var snapshot = Assert.Single(snapshots);
        Assert.Equal(ConnectionPhase.Idle, snapshot.Phase);
        Assert.True(snapshot.HasTailSelected);
        Assert.True(snapshot.IsWindowsTail);
    }

    [Fact]
    public void OnTailChanged_WindowsTail_SetsFlag()
    {
        using var coordinator = new AppCoordinator();
        AppState? received = null;
        coordinator.StateChanged += snapshot => received = snapshot;

        coordinator.OnTailChanged(isWindowsTail: true, targetIp: "10.0.0.1");

        Assert.True(received!.IsWindowsTail);
    }

    [Fact]
    public void UpdateEffectiveTailType_PublishesWithoutChangingPhaseOrSelection()
    {
        using var coordinator = new AppCoordinator();
        coordinator.OnTailChanged(isWindowsTail: true, targetIp: "10.0.0.1");
        coordinator.TransitionTo(ConnectionPhase.Pinging);
        var transitions = new List<(ConnectionPhase From, ConnectionPhase To)>();
        var snapshots = new List<AppState>();
        coordinator.PhaseTransitioned += (from, to) => transitions.Add((from, to));
        coordinator.StateChanged += snapshots.Add;

        coordinator.UpdateEffectiveTailType(isWindowsTail: false);

        Assert.Empty(transitions);
        var snapshot = Assert.Single(snapshots);
        Assert.Equal(ConnectionPhase.Pinging, snapshot.Phase);
        Assert.True(snapshot.HasTailSelected);
        Assert.False(snapshot.IsWindowsTail);
    }

    [Fact]
    public void RequestSshDisconnect_TransitionsToDisconnected()
    {
        using var coordinator = new AppCoordinator();
        coordinator.TransitionTo(ConnectionPhase.Connected);

        ConnectionPhase? toPhase = null;
        coordinator.PhaseTransitioned += (_, to) => toPhase = to;
        coordinator.RequestSshDisconnect();

        Assert.Equal(ConnectionPhase.Disconnected, toPhase);
    }

    [Fact(Timeout = 10_000)]
    public async Task RegisteredSshFailure_TransitionsConnectingToIdleAndSurfacesStatus()
    {
        using var sshManager = new SshConnectionManager();
        using var module = new SshModule(sshManager, syncContext: null, CancellationToken.None);
        using var coordinator = new AppCoordinator();
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(false, "authentication denied"));
        coordinator.RegisterSshModule(module);
        var events = new List<string>();
        coordinator.PhaseTransitioned += (from, to) => events.Add($"phase:{from}->{to}");
        coordinator.StatusRequested += (message, kind) => events.Add($"status:{kind}:{message}");

        await coordinator.RequestSshConnectAsync("192.0.2.1", "user", "password");

        Assert.Equal(ConnectionPhase.Idle, coordinator.CurrentPhase);
        Assert.Equal(
            new[]
            {
                "phase:Idle->Connecting",
                "phase:Connecting->Idle",
                "status:Error:SSH connection failed: authentication denied",
            },
            events);
        Assert.False(module.IsActive);
        Assert.False(module.IsConnecting);
    }

    [Fact(Timeout = 10_000)]
    public async Task RegisteredSshRecoveryEnded_TransitionsRecoveringToDisconnected()
    {
        using var sshManager = new SshConnectionManager();
        using var module = new SshModule(sshManager, syncContext: null, CancellationToken.None);
        using var coordinator = new AppCoordinator();
        module._clock = new FakeTimeProvider();
        module._pingFunc = _ => Task.FromResult(false);
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        coordinator.RegisterSshModule(module);
        coordinator.OnTailChanged(isWindowsTail: false, targetIp: "192.0.2.1");
        var transitions = new List<(ConnectionPhase from, ConnectionPhase to)>();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.PhaseTransitioned += (from, to) => transitions.Add((from, to));
        coordinator.PhaseTransitioned += (_, to) =>
        {
            if (to == ConnectionPhase.Disconnected) disconnected.TrySetResult();
        };
        module.RecoveryEnded += () => recoveryEnded.TrySetResult();

        var recoveryStarted = false;
        var recoveryObserved = false;
        try
        {
            await coordinator.RequestSshConnectAsync("192.0.2.1", "user", "password");
            Assert.Equal(ConnectionPhase.Connected, coordinator.CurrentPhase);

            module.HealthTimerCallbackForTest();
            recoveryStarted = module.IsAutoRecovering;
            Assert.Equal(ConnectionPhase.Recovering, coordinator.CurrentPhase);
            Assert.True(recoveryStarted);

            module.Disconnect();
            await Task.WhenAll(recoveryEnded.Task, disconnected.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));
            recoveryObserved = true;

            Assert.Equal(ConnectionPhase.Disconnected, coordinator.CurrentPhase);
            Assert.Contains((ConnectionPhase.Connected, ConnectionPhase.Recovering), transitions);
            Assert.Contains((ConnectionPhase.Recovering, ConnectionPhase.Disconnected), transitions);
        }
        finally
        {
            if (module.IsActive || module.IsAutoRecovering) module.Disconnect();
            if (recoveryStarted && !recoveryObserved)
            {
                try { await recoveryEnded.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task ExpectedRestartLoss_ReusesRecoveryWithRestartingStatus()
    {
        using var sshManager = new SshConnectionManager();
        using var module = new SshModule(sshManager, syncContext: null, CancellationToken.None);
        using var coordinator = new AppCoordinator();
        module._pingFunc = _ => Task.FromResult(false);
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        coordinator.RegisterSshModule(module);
        coordinator.OnTailChanged(isWindowsTail: false, targetIp: "192.0.2.1");
        var statuses = new List<(string Text, StatusKind Kind)>();
        coordinator.StatusRequested += (text, kind) => statuses.Add((text, kind));

        await coordinator.RequestSshConnectAsync("192.0.2.1", "user", "password");
        coordinator.ArmExpectedPowerAction(RemoteCommandKind.Restart);
        module.HealthTimerCallbackForTest();

        Assert.Equal(ConnectionPhase.Recovering, coordinator.CurrentPhase);
        Assert.True(module.IsAutoRecovering);
        Assert.Equal(("Restarting", StatusKind.Error), Assert.Single(statuses));
    }

    [Fact(Timeout = 10_000)]
    public async Task ExpectedShutdownLoss_ReusesDisconnectWithoutStartingRecovery()
    {
        using var sshManager = new SshConnectionManager();
        using var module = new SshModule(sshManager, syncContext: null, CancellationToken.None);
        using var coordinator = new AppCoordinator();
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        coordinator.RegisterSshModule(module);
        coordinator.OnTailChanged(isWindowsTail: false, targetIp: "192.0.2.1");
        int disconnected = 0;
        int statuses = 0;
        coordinator.SshDisconnected += () => disconnected++;
        coordinator.StatusRequested += (_, _) => statuses++;

        await coordinator.RequestSshConnectAsync("192.0.2.1", "user", "password");
        coordinator.ArmExpectedPowerAction(RemoteCommandKind.Shutdown);
        module.HealthTimerCallbackForTest();

        Assert.Equal(ConnectionPhase.Disconnected, coordinator.CurrentPhase);
        Assert.False(module.IsAutoRecovering);
        Assert.Equal(1, disconnected);
        Assert.Equal(0, statuses);
    }

    [Fact(Timeout = 10_000)]
    public async Task ExpiredShutdownIntent_DoesNotSuppressUnexpectedLossRecovery()
    {
        var clock = new FakeTimeProvider();
        using var sshManager = new SshConnectionManager();
        using var module = new SshModule(sshManager, syncContext: null, CancellationToken.None);
        using var coordinator = new AppCoordinator(clock);
        module._clock = clock;
        module._pingFunc = _ => Task.FromResult(false);
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () => Task.CompletedTask;
        coordinator.RegisterSshModule(module);
        coordinator.OnTailChanged(isWindowsTail: false, targetIp: "192.0.2.1");
        var statuses = new List<string>();
        coordinator.StatusRequested += (text, _) => statuses.Add(text);

        await coordinator.RequestSshConnectAsync("192.0.2.1", "user", "password");
        coordinator.ArmExpectedPowerAction(RemoteCommandKind.Shutdown);
        clock.Advance(TimeSpan.FromSeconds(31));
        module.HealthTimerCallbackForTest();

        Assert.Equal(ConnectionPhase.Recovering, coordinator.CurrentPhase);
        Assert.True(module.IsAutoRecovering);
        Assert.Equal("Connection lost - retrying", Assert.Single(statuses));
    }

    [Fact]
    public void ValidTransitionTable_MatchesLiveConnectionFlows()
    {
        var expected = new HashSet<(ConnectionPhase From, ConnectionPhase To)>
        {
            (ConnectionPhase.Idle, ConnectionPhase.Pinging),
            (ConnectionPhase.Idle, ConnectionPhase.Connecting),
            (ConnectionPhase.Pinging, ConnectionPhase.Ready),
            (ConnectionPhase.Pinging, ConnectionPhase.Idle),
            (ConnectionPhase.Ready, ConnectionPhase.Connecting),
            (ConnectionPhase.Ready, ConnectionPhase.Idle),
            (ConnectionPhase.Ready, ConnectionPhase.Pinging),
            (ConnectionPhase.Ready, ConnectionPhase.Disconnected),
            (ConnectionPhase.Connecting, ConnectionPhase.Connected),
            (ConnectionPhase.Connecting, ConnectionPhase.Idle),
            (ConnectionPhase.Connected, ConnectionPhase.Disconnected),
            (ConnectionPhase.Connected, ConnectionPhase.Recovering),
            (ConnectionPhase.Connected, ConnectionPhase.Idle),
            (ConnectionPhase.Disconnected, ConnectionPhase.Idle),
            (ConnectionPhase.Disconnected, ConnectionPhase.Pinging),
            (ConnectionPhase.Recovering, ConnectionPhase.Connected),
            (ConnectionPhase.Recovering, ConnectionPhase.Disconnected),
            (ConnectionPhase.Recovering, ConnectionPhase.Idle),
        };

        foreach (var from in Enum.GetValues<ConnectionPhase>())
        foreach (var to in Enum.GetValues<ConnectionPhase>())
        {
            if (from == to) continue;
            Assert.Equal(
                expected.Contains((from, to)),
                AppCoordinator.IsValidTransition(from, to));
        }
    }

    [Theory]
    [InlineData(1, 4)] // Pinging → Connected (skips Ready/Connecting)
    [InlineData(0, 4)] // Idle → Connected (skips everything)
    public void TransitionTo_InvalidTransition_RemainsDiagnosticOnly(int fromInt, int toInt)
    {
        var from = (ConnectionPhase)fromInt;
        var to = (ConnectionPhase)toInt;
        using var coordinator = new AppCoordinator();

        if (from != ConnectionPhase.Idle)
            coordinator.TransitionTo(from);

        Assert.False(AppCoordinator.IsValidTransition(from, to));

        // Validation is diagnostic-only: it logs but deliberately does not block.
        coordinator.TransitionTo(to);
        Assert.Equal(to, coordinator.CurrentPhase);
    }
}
