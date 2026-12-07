using System;
using System.Collections.Generic;
using TheConnectorApp;
using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests.Integration;

public class CoordinatorIntegrationTests
{
    /// <summary>
    /// Verify the phase transition sequence for a normal ping → connect → disconnect cycle.
    /// </summary>
    [Fact]
    public void PhaseTransitionSequence_NormalCycle()
    {
        using var coordinator = new AppCoordinator();

        var phases = new List<ConnectionPhase>();
        coordinator.PhaseTransitioned += (oldPhase, newPhase) => phases.Add(newPhase);

        coordinator.TransitionTo(ConnectionPhase.Pinging);
        coordinator.TransitionTo(ConnectionPhase.Ready);
        coordinator.TransitionTo(ConnectionPhase.Connecting);
        coordinator.TransitionTo(ConnectionPhase.Connected);
        coordinator.TransitionTo(ConnectionPhase.Disconnected);

        Assert.Equal(new[]
        {
            ConnectionPhase.Pinging,
            ConnectionPhase.Ready,
            ConnectionPhase.Connecting,
            ConnectionPhase.Connected,
            ConnectionPhase.Disconnected
        }, phases);
    }

}
