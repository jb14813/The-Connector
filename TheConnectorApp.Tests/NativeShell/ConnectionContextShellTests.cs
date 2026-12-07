using System;
using System.Collections.Generic;
using System.Windows.Forms;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection(CredentialStoreTestCollection.Name)]
public class ConnectionContextShellTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MainTabSwitchPreservesContextHostAndRemovalOrExitRevokesIt(bool appExit)
    {
        await using var peer = await BrokerPeer.Create();
        using var form = new Form1 { StartPosition = FormStartPosition.Manual, Left = -20000, Top = -20000 };
        form.Show();
        var contexts = (List<ConnectionContext>)typeof(Form1).GetField("_contexts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
        using var original = contexts[0];
        contexts[0] = peer.Context;
        var host = peer.Context.ShellCompanion;
        var opened = await peer.Open(1); await peer.Next(ShellFrameKind.SessionReady);
        Invoke(form, "CreateBlankTab");
        Invoke(form, "SwitchTab", 0);
        Invoke(form, "OnFleetToggleRequested");
        Invoke(form, "OnFleetToggleRequested");
        Assert.Same(host, peer.Context.ShellCompanion);
        await peer.Send(ShellFrameKind.InputText, 1, opened.Header.SessionId, ShellWire.EncodeText("independent"), 11);
        await peer.Next(ShellFrameKind.InputAccepted);
        await ShellSessionTests.Until(() => peer.Source.Channels[0].WrittenText == "independent");
        if (appExit) form.Dispose(); else Invoke(form, "CloseTab", 0);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.PresentAsync(CancellationToken.None));
        Assert.Throws<ObjectDisposedException>(() => peer.Context.ShellCompanion);
        Assert.False(peer.Context.ShellSessions.IsAvailable);
        await peer.Next(ShellFrameKind.SessionEnded);
        await ShellSessionTests.Until(() => peer.Context.ShellSessions.ReservedCount == 0);
        Assert.Equal(1, peer.Source.Channels[0].DisposeCount);
    }

    private static void Invoke(Form1 form, string method, params object[] args) =>
        typeof(Form1).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, args);
    [Fact]
    public async Task ContextLazilyOwnsOneHostAndRevocationDoesNotInvalidateTransport()
    {
        using var context = Create(new());
        var host = context.ShellCompanion;
        Assert.Same(host, context.ShellCompanion);
        context.RevokeShellCompanion(ShellCompanionStopReason.ContextRemoved);
        await host.DisposeAsync();
        Assert.True(context.ShellSessions.IsAvailable);
        Assert.NotSame(host, context.ShellCompanion);
        context.Dispose();
        Assert.Throws<ObjectDisposedException>(() => context.ShellCompanion);
    }

    [Fact]
    public async Task RetargetAndClearRevokeHostButDisconnectRetainsPresentation()
    {
        using var context = Create(new());
        var original = context.ShellCompanion;
        context.RequestDisconnect();
        Assert.Same(original, context.ShellCompanion);
        context.SelectTail("new", "192.0.2.22", false);
        Assert.NotSame(original, context.ShellCompanion);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => original.PresentAsync(CancellationToken.None));
        var selected = context.ShellCompanion;
        context.ClearTail();
        Assert.NotSame(selected, context.ShellCompanion);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => selected.PresentAsync(CancellationToken.None));
    }

    private static ConnectionContext Create(ControlledShellSource source)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        return new ConnectionContext(null, new ProcessLauncherModule(messaging, new TestProcessStarter().Start),
            new PortManager(), shellSource: source);
    }

    [Theory]
    [InlineData("retarget")]
    [InlineData("clear")]
    [InlineData("disconnect")]
    [InlineData("recovery")]
    [InlineData("disconnected")]
    public async Task ContextBoundariesInvalidateSessionsAndDisableNewOpens(string boundary)
    {
        var source = new ControlledShellSource();
        using var context = Create(source);
        var session = await ShellSessionTests.Open(context.ShellSessions);
        switch (boundary)
        {
            case "retarget": context.SelectTail("new", "192.0.2.1", false); break;
            case "clear": context.ClearTail(); break;
            case "disconnect": context.RequestDisconnect(); break;
            case "recovery": Invoke(context, "OnRecoveryStarted"); break;
            case "disconnected": Invoke(context, "OnCoordinatorSshDisconnected"); break;
        }
        Assert.False(session.TryQueueInput("stale"));
        Assert.False(context.ShellSessions.IsAvailable);
        await session.Completion.WaitAsync(ShellSessionTests.Deadline);
    }

    [WinFormsFact]
    public async Task AuthenticatedConnectionEnablesOriginallyWindowsTargetAndReconnectDoesNotReplayOldShell()
    {
        var source = new ControlledShellSource { Available = false };
        using var context = Create(source);
        context.SelectTail("RDP candidate", "192.0.2.240", true);
        Assert.False(context.ShellSessions.IsAvailable);
        context.ConfigureSshConnectForTest((_, _, _) =>
        {
            source.Available = true;
            return Task.FromResult(new SshConnectResult(true, ""));
        });
        await context.RequestConnect("test-user", "test-password");
        var old = await ShellSessionTests.Open(context.ShellSessions);
        context.RequestDisconnect();
        await old.Completion.WaitAsync(ShellSessionTests.Deadline);
        await context.RequestConnect("test-user", "test-password");
        Assert.Equal(1, source.OpenCalls);
        Assert.False(old.TryQueueInput("old"));
        Assert.True(context.ShellSessions.IsAvailable, $"Phase: {context.Phase}; Status: {context.StatusText}; source: {source.Available}");
        var current = await ShellSessionTests.Open(context.ShellSessions);
        current.TryQueueInput("new");
        await ShellSessionTests.Until(() => source.Channels[1].WrittenText == "new");
    }

    [Fact]
    public async Task RetargetingOneContextDoesNotInvalidateAnotherContextsShell()
    {
        var source = new ControlledShellSource();
        var otherSource = new ControlledShellSource();
        using var context = Create(source);
        using var other = Create(otherSource);
        var old = await ShellSessionTests.Open(context.ShellSessions);
        var current = await ShellSessionTests.Open(other.ShellSessions);
        context.ClearTail();
        Assert.False(old.TryQueueInput("stale"));
        Assert.True(current.TryQueueInput("independent"));
        await ShellSessionTests.Until(() => otherSource.Channels[0].WrittenText == "independent");
    }

    [Fact]
    public async Task DisposeDisconnectsManagerBeforeWaitingForStillConstructingChannel()
    {
        using var gate = new ManualResetEventSlim();
        var source = new ControlledShellSource { OpenGate = gate };
        var context = Create(source);
        var manager = (SshConnectionManager)typeof(ConnectionContext)
            .GetField("_sshManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(context)!;
        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ShellTransportInvalidated += () => invalidated.TrySetResult();
        Assert.True(context.ShellSessions.TryOpen(80, 24, out var session));
        try
        {
            await source.OpenEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            context.Dispose();
            Assert.True(invalidated.Task.IsCompleted);
            Assert.True(session!.Ended.IsCompleted);
            Assert.False(session.Completion.IsCompleted);
            Assert.False(context.ShellSessions.TryOpen(80, 24, out _));
        }
        finally { gate.Set(); context.Dispose(); }
        await session!.Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(1, source.Channels[0].DisposeCount);
    }

    [Fact]
    public void DisconnectedManagerRejectsShellCaptureAndNotifiesEveryDetach()
    {
        using var manager = new SshConnectionManager();
        Assert.False(manager.TryCaptureShellTransport(out var capture));
        Assert.Null(capture);
        int invalidations = 0;
        manager.ShellTransportInvalidated += () => invalidations++;
        manager.Disconnect();
        Assert.False(manager.TryCaptureShellTransport(out capture));
        Assert.Null(capture);
        Assert.Equal(1, invalidations);
        manager.Disconnect();
        Assert.Equal(2, invalidations);
        Assert.False(manager.TryCaptureShellTransport(out capture));
        Assert.Null(capture);
    }

    private static void Invoke(ConnectionContext context, string method) =>
        typeof(ConnectionContext).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(context, null);
}
