using System;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection(CredentialStoreTestCollection.Name)]
public sealed class ConnectionContextCcsShellTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    [Fact]
    public async Task CcsUsesItsOwnAuthenticatedOwnerAndLeavesMainShellWorking()
    {
        var main = new ControlledShellSource();
        var ccs = new ControlledCcsSource();
        using var context = Create(main, ccs);
        var mainSession = await ShellSessionTests.Open(context.ShellSessions);
        Assert.True(await context.PrepareCcsShellAsync("ccs-user", "test-password"));
        Assert.Equal("127.0.0.1", ccs.Identity!.NetworkHost);
        Assert.Equal(45678, ccs.Identity.NetworkPort);
        Assert.Equal($"theconnector-ccs-{context.TabSlug}", ccs.Identity.KnownHostName);
        Assert.Equal("ccs-user", ccs.Username);
        Assert.Equal("test-password", ccs.Password);
        Assert.NotSame(context.ShellCompanion, context.CcsShellCompanion);
        var ccsSession = await ShellSessionTests.Open(context.CcsShellSessions);
        Assert.True(ccsSession.TryQueueInput("ccs-only"));
        Assert.True(mainSession.TryQueueInput("main-only"));
        await ShellSessionTests.Until(() => ccs.Transport.Channels[0].WrittenText == "ccs-only" && main.Channels[0].WrittenText == "main-only");
        ccs.Invalidate();
        await ccsSession.Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.False(context.CcsShellSessions.IsAvailable);
        Assert.False(mainSession.Ended.IsCompleted);
        Assert.True(context.ShellSessions.IsAvailable);
        Assert.Equal(1, ccs.ConnectCalls);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("recovery")]
    [InlineData("disconnected")]
    [InlineData("retarget")]
    [InlineData("clear")]
    [InlineData("dispose")]
    public async Task ContextBoundaryRejectsLateCcsAuthentication(string boundary)
    {
        var ccs = new ControlledCcsSource { ReleaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var context = Create(new(), ccs);
        var opening = context.PrepareCcsShellAsync("ccs", "password");
        await ccs.ConnectEntered.Task.WaitAsync(ShellSessionTests.Deadline);
        Boundary(context, boundary);
        ccs.ReleaseConnect.SetResult();
        Assert.False(await opening.WaitAsync(ShellSessionTests.Deadline));
        Assert.False(context.CcsShellSessions.IsAvailable);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("recovery")]
    [InlineData("disconnected")]
    [InlineData("retarget")]
    [InlineData("clear")]
    [InlineData("dispose")]
    public async Task ContextBoundaryClosesCcsChannelsButNotAnotherTail(string boundary)
    {
        using var context = Create(new(), new());
        using var other = Create(new(), new());
        Assert.True(await context.PrepareCcsShellAsync("ccs", "password"));
        Assert.True(await other.PrepareCcsShellAsync("ccs", "password"));
        var session = await ShellSessionTests.Open(context.CcsShellSessions);
        var independent = await ShellSessionTests.Open(other.CcsShellSessions);
        Boundary(context, boundary);
        await session.Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.False(session.TryQueueInput("stale"));
        Assert.False(context.CcsShellSessions.IsAvailable);
        Assert.True(independent.TryQueueInput("still-live"));
    }

    [Fact]
    public async Task FailureDoesNotLaunchExternalPasswordPromptOrEnableCcsChannels()
    {
        var ccs = new ControlledCcsSource { Result = new(false, "CCS authentication failed.") };
        var starter = new TestProcessStarter();
        using var context = Create(new(), ccs, starter);
        string? error = null;
        context.MessageRequested += (_, message, _) => error = message;
        await context.LaunchCcsShell("ccs", "password");
        Assert.Contains("authentication failed", error);
        Assert.Empty(starter.Calls);
        Assert.False(context.CcsShellSessions.IsAvailable);
        Assert.True(context.ShellSessions.IsAvailable);
    }

    [Fact]
    public async Task MissingMainTransportDoesNotAttemptCcsLogin()
    {
        var ccs = new ControlledCcsSource();
        using var context = Create(new(), ccs);
        context.RequestDisconnect();
        Assert.False(await context.PrepareCcsShellAsync("ccs", "password"));
        Assert.Equal(0, ccs.ConnectCalls);
    }

    [Fact]
    public async Task RetargetRevokesBothPresentationsWhileDisconnectRetainsThem()
    {
        using var context = Create(new(), new());
        var main = context.ShellCompanion;
        var ccs = context.CcsShellCompanion;
        context.RequestDisconnect();
        Assert.Same(main, context.ShellCompanion);
        Assert.Same(ccs, context.CcsShellCompanion);
        context.SelectTail("OTHER", "192.0.2.25", false);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => main.PresentAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => ccs.PresentAsync(CancellationToken.None));
        Assert.NotSame(ccs, context.CcsShellCompanion);
    }

    private static void Boundary(ConnectionContext context, string boundary)
    {
        switch (boundary)
        {
            case "disconnect": context.RequestDisconnect(); break;
            case "recovery": Invoke(context, "OnRecoveryStarted"); break;
            case "disconnected": Invoke(context, "OnCoordinatorSshDisconnected"); break;
            case "retarget": context.SelectTail("OTHER", "192.0.2.25", false); break;
            case "clear": context.ClearTail(); break;
            case "dispose": context.Dispose(); break;
        }
    }

    private static void Invoke(ConnectionContext context, string method) => typeof(ConnectionContext)
        .GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(context, null);

    private static ConnectionContext Create(ControlledShellSource main, ControlledCcsSource ccs, TestProcessStarter? starter = null)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var context = new ConnectionContext(null, new ProcessLauncherModule(messaging, (starter ?? new()).Start),
            new PortManager(), shellSource: main, ccsShellSource: ccs);
        context.SelectTail("TEST", "192.0.2.24", false);
        context.ShellSessions.NotifyTransportAvailable();
        context.SetCurrentTunnelPortsForTest(new TunnelPorts(5900, "127.64.0.1", 80, 8080, 45678, 2121));
        return context;
    }

    private sealed class ControlledCcsSource : ICcsShellSessionSource
    {
        internal readonly ControlledShellSource Transport = new() { Available = false };
        internal readonly TaskCompletionSource ConnectEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? ReleaseConnect;
        internal SshConnectResult Result = new(true, null);
        internal int ConnectCalls;
        internal SshHostKeyIdentity? Identity;
        internal string? Username, Password;
        public event Action? ShellTransportInvalidated
        {
            add => Transport.ShellTransportInvalidated += value;
            remove => Transport.ShellTransportInvalidated -= value;
        }
        public bool TryCaptureShellTransport(out ShellTransportCapture? capture) => Transport.TryCaptureShellTransport(out capture);
        public async Task<SshConnectResult> ConnectAsync(SshHostKeyIdentity identity, string username, string password, CancellationToken ct)
        {
            ConnectCalls++; Identity = identity; Username = username; Password = password;
            ConnectEntered.TrySetResult();
            if (ReleaseConnect is not null) await ReleaseConnect.Task;
            Transport.Available = Result.Success;
            return Result;
        }
        public void Invalidate() { Transport.Available = false; Transport.ReplaceTransport(); }
        public ValueTask DisposeAsync() { Invalidate(); return ValueTask.CompletedTask; }
    }
}
