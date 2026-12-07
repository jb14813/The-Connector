using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.NativeShell;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public sealed class CcsShellSessionSourceTests
{
    private static readonly SshHostKeyIdentity Identity = new("127.0.0.1", 45678, "theconnector-ccs-tab1", "TAIL CCS");

    [Fact]
    public async Task ConnectedTransport_IsReusedAndChannelsDoNotOwnClient()
    {
        var transport = new Transport();
        var calls = 0;
        await using var source = new CcsShellSessionSource(new Verifier(), (identity, user, password, _) =>
        {
            Assert.Equal(Identity, identity);
            Assert.Equal("ccs-user", user);
            Assert.Equal("saved-password", password);
            calls++;
            return transport;
        });
        Assert.True((await source.ConnectAsync(Identity, "ccs-user", "saved-password", default)).Success);
        Assert.True(source.TryCaptureShellTransport(out var first));
        using (var channel = first!.Open(80, 24))
        {
            Assert.Equal((80, 24), transport.Size);
            channel.Resize(120, 40);
            Assert.Equal((120, 40), transport.Size);
        }
        Assert.True(transport.IsConnected);
        Assert.Equal(0, transport.Disposals);
        Assert.True((await source.ConnectAsync(Identity, "ccs-user", "changed-not-needed", default)).Success);
        Assert.Equal(1, calls);
        Assert.True(source.TryCaptureShellTransport(out var second));
        Assert.Equal(first.Identity, second!.Identity);
    }

    [Fact]
    public async Task Invalidate_RevokesCaptureBeforePhysicalCleanupAndAllowsExplicitReconnect()
    {
        var first = new Transport();
        var second = new Transport();
        var queue = new Queue<Transport>(new[] { first, second });
        await using var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => queue.Dequeue());
        Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        Assert.True(source.TryCaptureShellTransport(out var capture));
        var events = 0;
        source.ShellTransportInvalidated += () => { events++; Assert.False(source.TryCaptureShellTransport(out _)); };
        source.Invalidate();
        Assert.False(capture!.UseIfCurrent(() => throw new Exception("stale action")));
        Assert.Equal(1, events);
        await first.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        Assert.True(source.TryCaptureShellTransport(out var replacement));
        Assert.NotEqual(capture.Identity, replacement!.Identity);
    }

    [Fact]
    public async Task Invalidate_CancelsPendingAndQueuedRequestsWithoutPublishingLateSuccess()
    {
        var release = Signal();
        var pending = new Transport { Connect = _ => release.Task };
        var calls = 0;
        await using var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => { calls++; return pending; });
        var first = source.ConnectAsync(Identity, "ccs", "pass", default);
        Task<SshConnectResult>? queued = null;
        try
        {
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            queued = source.ConnectAsync(Identity, "ccs", "pass", default);
            source.Invalidate();
            await pending.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(source.TryCaptureShellTransport(out _));
        }
        finally { release.TrySetResult(); }
        Assert.False((await first).Success);
        Assert.False((await queued!).Success);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostKeyApproval_UsesRealGateAndAtMostOneRetry(bool accept)
    {
        var verifier = new Verifier { Trusted = false, Accept = accept };
        var calls = 0;
        var transports = new List<Transport>();
        await using var source = new CcsShellSessionSource(verifier, (_, _, _, gate) =>
        {
            calls++;
            var transport = new Transport { Connect = _ =>
            {
                if (!gate.Evaluate(new("ssh-ed25519", "test-key", "test-fingerprint", null)))
                    throw new IOException("host key rejected");
                return Task.CompletedTask;
            }};
            transports.Add(transport);
            return transport;
        });
        var result = await source.ConnectAsync(Identity, "ccs", "pass", default);
        Assert.Equal(accept, result.Success);
        Assert.Equal(accept ? 2 : 1, calls);
        Assert.Equal(1, verifier.Prompts);
        Assert.Equal(1, transports[0].Disposals);
        Assert.Equal(accept, source.TryCaptureShellTransport(out _));
    }

    [Fact]
    public async Task HostKeyApproval_DoesNotExpireWhileWaitingForHumanDecision()
    {
        CancellationToken networkToken = default;
        var expiredDuringPrompt = false;
        var verifier = new Verifier { Trusted = false, Accept = true };
        verifier.OnPrompt = () => expiredDuringPrompt = networkToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(1500));
        await using var source = new CcsShellSessionSource(verifier, (_, _, _, gate) => new Transport
        {
            Connect = ct =>
            {
                networkToken = ct;
                if (!gate.Evaluate(new("ssh-ed25519", "test-key", "test-fingerprint", null)))
                    throw new IOException("host key rejected");
                return Task.CompletedTask;
            }
        }, TimeSpan.FromMilliseconds(500));
        var result = await source.ConnectAsync(Identity, "ccs", "pass", default);
        Assert.False(expiredDuringPrompt);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task InvalidateDuringHostKeyPrompt_StillRejectsAcceptedLateDecision()
    {
        var prompted = Signal();
        using var release = new ManualResetEventSlim();
        var verifier = new Verifier { Trusted = false, Accept = true };
        verifier.OnPrompt = () => { prompted.TrySetResult(); release.Wait(); };
        var calls = 0;
        await using var source = new CcsShellSessionSource(verifier, (_, _, _, gate) =>
        {
            calls++;
            return new Transport { Connect = _ =>
            {
                if (!gate.Evaluate(new("ssh-ed25519", "test-key", "test-fingerprint", null)))
                    throw new IOException("host key rejected");
                return Task.CompletedTask;
            }};
        });
        var opening = source.ConnectAsync(Identity, "ccs", "pass", default);
        try
        {
            await prompted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            source.Invalidate();
        }
        finally { release.Set(); }
        Assert.False((await opening).Success);
        Assert.False(source.TryCaptureShellTransport(out _));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task FailedConnect_CanRetryOnlyOnNextRequest()
    {
        var calls = 0;
        var failed = new Transport { Connect = _ => throw new IOException("authentication failed") };
        await using var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => ++calls == 1 ? failed : new Transport());
        Assert.False((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        Assert.Equal(1, calls);
        Assert.Equal(1, failed.Disposals);
        Assert.False(source.TryCaptureShellTransport(out _));
        Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
    }

    [Fact]
    public async Task CancellationAndTimeout_ClosePendingClientAndPermitRetry()
    {
        foreach (var callerCancellation in new[] { true, false })
        {
            var pending = new Transport { Connect = ct => Task.Delay(Timeout.Infinite, ct) };
            var calls = 0;
            using var cancel = new CancellationTokenSource();
            await using var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => ++calls == 1 ? pending : new Transport(),
                callerCancellation ? TimeSpan.FromSeconds(15) : TimeSpan.FromMilliseconds(100));
            var opening = source.ConnectAsync(Identity, "ccs", "pass", cancel.Token);
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (callerCancellation) cancel.Cancel();
            Assert.False((await opening.WaitAsync(TimeSpan.FromSeconds(3))).Success);
            Assert.Equal(1, pending.Disposals);
            Assert.False(source.TryCaptureShellTransport(out _));
            Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        }
    }

    [Fact]
    public async Task Loss_RevokesOnlyThisSourceAndNeverReconnectsAutomatically()
    {
        var transport = new Transport();
        var calls = 0;
        await using var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => { calls++; return transport; });
        await using var other = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => new Transport());
        Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        Assert.True((await other.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        Assert.True(source.TryCaptureShellTransport(out var capture));
        transport.Fail();
        Assert.False(source.TryCaptureShellTransport(out _));
        Assert.False(capture!.UseIfCurrent(() => throw new Exception("stale action")));
        Assert.True(other.TryCaptureShellTransport(out _));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExplicitReconnect_WaitsForAllEarlierInvalidationNotifications()
    {
        var entered = new[] { Signal(), Signal() };
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var releases = new[] { releaseFirst, releaseSecond };
        var notifications = 0;
        var connections = 0;
        await using var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) =>
        {
            Interlocked.Increment(ref connections);
            return new Transport();
        });
        // Subscribe ahead of the real owner to expose the delayed-delivery race.
        source.ShellTransportInvalidated += () =>
        {
            var index = Interlocked.Increment(ref notifications) - 1;
            if (index >= 2) return;
            entered[index].TrySetResult();
            releases[index].Wait();
        };
        await using var owner = new ShellSessionOwner(source);
        Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        owner.NotifyTransportAvailable();
        var first = Task.Run(source.Invalidate);
        Task? second = null;
        Task<SshConnectResult>? reconnect = null;
        try
        {
            await entered[0].Task.WaitAsync(TimeSpan.FromSeconds(3));
            second = Task.Run(source.Invalidate);
            await entered[1].Task.WaitAsync(TimeSpan.FromSeconds(3));
            reconnect = source.ConnectAsync(Identity, "ccs", "pass", default);
            Assert.NotSame(reconnect, await Task.WhenAny(reconnect, Task.Delay(250)));
            Assert.Equal(1, Volatile.Read(ref connections));
            // Completing the newer notification must not bypass the older one.
            releaseSecond.Set();
            await second.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotSame(reconnect, await Task.WhenAny(reconnect, Task.Delay(250)));
            Assert.Equal(1, Volatile.Read(ref connections));
            releaseFirst.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True((await reconnect.WaitAsync(TimeSpan.FromSeconds(3))).Success);
            owner.NotifyTransportAvailable();
            Assert.True(owner.IsAvailable);
            Assert.True(owner.TryOpen(80, 24, out var session));
            Assert.True(await session!.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
            session.Close();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(owner.IsAvailable);
        }
        finally
        {
            releaseFirst.Set(); releaseSecond.Set();
            await first;
            if (second is not null) await second;
            if (reconnect is not null) await reconnect;
        }
    }

    [Fact]
    public async Task ConcurrentInvalidateAndDispose_WaitForBlockedPhysicalDisconnect()
    {
        using var release = new ManualResetEventSlim();
        var transport = new Transport { DisconnectAction = () => release.Wait() };
        var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => transport);
        Task? cleanup = null;
        try
        {
            Assert.True((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
            var invalidation = Task.Run(source.Invalidate);
            cleanup = source.DisposeAsync().AsTask();
            await transport.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await invalidation.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(cleanup.IsCompleted);
            Assert.False(source.TryCaptureShellTransport(out _));
        }
        finally { release.Set(); await source.DisposeAsync(); }
        await cleanup!.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, transport.Disposals);
    }

    [Fact]
    public async Task Dispose_WaitsForPendingConnectAndRejectsFurtherRequests()
    {
        var release = Signal();
        var pending = new Transport { Connect = _ => release.Task };
        var source = new CcsShellSessionSource(new Verifier(), (_, _, _, _) => pending);
        var opening = source.ConnectAsync(Identity, "ccs", "pass", default);
        Task? cleanup = null;
        try
        {
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cleanup = source.DisposeAsync().AsTask();
            await pending.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(cleanup.IsCompleted);
            Assert.False((await source.ConnectAsync(Identity, "ccs", "pass", default)).Success);
        }
        finally { release.TrySetResult(); await source.DisposeAsync(); }
        await cleanup!.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False((await opening).Success);
        Assert.Equal(1, pending.Disposals);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Transport : ICcsShellTransport
    {
        public event Action? Lost;
        public bool IsConnected { get; private set; }
        public Func<CancellationToken, Task> Connect = _ => Task.CompletedTask;
        public TaskCompletionSource Started = Signal(), Disconnected = Signal();
        public int Disposals;
        public Action? DisconnectAction;
        public (int, int) Size;
        public async Task ConnectAsync(CancellationToken ct) { Started.TrySetResult(); await Connect(ct); IsConnected = true; }
        public void Disconnect() { IsConnected = false; Disconnected.TrySetResult(); DisconnectAction?.Invoke(); }
        public void Dispose() { Interlocked.Increment(ref Disposals); IsConnected = false; }
        public void Fail() { IsConnected = false; Lost?.Invoke(); }
        public IShellChannel Open(int columns, int rows) { Size = (columns, rows); return new Channel(this); }
        private sealed class Channel(Transport transport) : IShellChannel
        {
            public Stream Stream { get; } = new MemoryStream();
            public void Resize(int columns, int rows) => transport.Size = (columns, rows);
            public void Dispose() => Stream.Dispose();
        }
    }
    private sealed class Verifier : ISshHostKeyVerifier
    {
        public bool Trusted = true, Accept;
        public int Prompts;
        public Action? OnPrompt;
        public bool HasKnownHostEntry(SshHostKeyIdentity identity) => Trusted;
        public SshHostKeyVerifyResult Verify(SshHostKeyIdentity identity, SshHostKeyPresented key, bool allowPrompt)
        {
            if (allowPrompt) { Prompts++; OnPrompt?.Invoke(); if (Accept) Trusted = true; }
            return new(Trusted, Trusted ? null : SshHostKeyPromptKind.Unknown);
        }
        public SshHostKeyVerifyResult VerifyAll(SshHostKeyIdentity identity, IReadOnlyList<SshHostKeyPresented> keys, bool allowPrompt) =>
            Verify(identity, keys[0], allowPrompt);
    }
}
