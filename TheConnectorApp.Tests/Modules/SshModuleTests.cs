using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

public class SshModuleTests
{
    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_FailureAfterDisconnect_DoesNotRaiseStaleFailure(bool throwFailure)
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<string>();
        module.ConnectionFailed += failures.Add;
        module.ConnectTransportAsyncForTest = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            if (throwFailure) throw new InvalidOperationException("late failure");
            return new SshConnectResult(false, "late failure");
        };

        var connectTask = module.ConnectAsync("192.0.2.1", "user", "password");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            module.Disconnect();
            release.TrySetResult();
            await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(failures);
            Assert.False(module.IsConnecting);
        }
        finally
        {
            release.TrySetResult();
            try { await connectTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* Preserve the primary test failure. */ }
        }
    }

    [Fact]
    public async Task ConnectAsync_AfterDispose_DoesNotStartTransport()
    {
        using var sshMgr = new SshConnectionManager();
        var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        var transportCalls = 0;
        module.ConnectTransportAsyncForTest = (_, _, _) =>
        {
            transportCalls++;
            return Task.FromResult(new SshConnectResult(false, "unexpected"));
        };
        module.Dispose();

        await module.ConnectAsync("192.0.2.1", "user", "password");

        Assert.Equal(0, transportCalls);
        Assert.False(module.IsConnecting);
    }

    [WinFormsFact(Timeout = 10_000)]
    public async Task ConnectAsync_DisconnectThenReplacement_SerializesAttemptsAndKeepsReplacementActive()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        Assert.False(module.IsConnecting);

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectCalls = 0;
        var concurrentCalls = 0;
        var maxConcurrentCalls = 0;
        var concurrencyGate = new object();
        var disconnectCalls = 0;
        var connectedCalls = 0;

        module.DisconnectTransportAsyncForTest = () =>
        {
            Interlocked.Increment(ref disconnectCalls);
            return Task.CompletedTask;
        };
        module.ConnectTransportAsyncForTest = async (_, _, _) =>
        {
            var call = Interlocked.Increment(ref connectCalls);
            var concurrent = Interlocked.Increment(ref concurrentCalls);
            lock (concurrencyGate)
            {
                maxConcurrentCalls = Math.Max(maxConcurrentCalls, concurrent);
            }
            try
            {
                if (call == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task;
                }
                else
                {
                    Assert.Equal(2, call);
                    Assert.Equal(2, Volatile.Read(ref disconnectCalls));
                    secondEntered.TrySetResult();
                    await releaseSecond.Task;
                }
                return new SshConnectResult(true, null);
            }
            finally
            {
                Interlocked.Decrement(ref concurrentCalls);
            }
        };
        module.Connected += () => connectedCalls++;

        var firstTask = module.ConnectAsync("192.0.2.1", "first", "password");
        Task? secondTask = null;
        try
        {
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(module.IsConnecting);

            module.Disconnect();
            secondTask = module.ConnectAsync("192.0.2.2", "second", "password");

            Assert.Equal(1, Volatile.Read(ref connectCalls));
            Assert.False(secondEntered.Task.IsCompleted);

            releaseFirst.TrySetResult();
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(module.IsConnecting);

            releaseSecond.TrySetResult();
            await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, connectCalls);
            Assert.Equal(1, maxConcurrentCalls);
            Assert.Equal(2, disconnectCalls);
            Assert.Equal(1, connectedCalls);
            Assert.True(module.IsActive);
            Assert.False(module.IsConnecting);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            try { await firstTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (secondTask is not null)
            {
                try { await secondTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task ConnectAsync_SuccessAfterDispose_CleansTransportWithoutPublishingState()
    {
        using var sshMgr = new SshConnectionManager();
        var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectCalls = 0;
        var connectedCalls = 0;
        module.ConnectTransportAsyncForTest = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return new SshConnectResult(true, null);
        };
        module.DisconnectTransportAsyncForTest = () =>
        {
            disconnectCalls++;
            return Task.CompletedTask;
        };
        module.Connected += () => connectedCalls++;

        var connectTask = module.ConnectAsync("192.0.2.1", "user", "password");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            module.Dispose();
            release.TrySetResult();
            await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, disconnectCalls);
            Assert.Equal(0, connectedCalls);
            Assert.False(module.IsActive);
            Assert.False(module.IsConnecting);
        }
        finally
        {
            release.TrySetResult();
            try { await connectTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            module.Dispose();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task ConnectAsync_ConnectedSetupThrows_RollsBackSessionAndReportsFailure()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        var disconnectCalls = 0;
        var disconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<string>();
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = async () =>
        {
            disconnectCalls++;
            disconnectEntered.TrySetResult();
            await releaseDisconnect.Task;
        };
        module.Connected += () => throw new InvalidOperationException("lease setup failed");
        module.ConnectionFailed += failures.Add;

        var connectTask = module.ConnectAsync("192.0.2.1", "user", "password");
        try
        {
            await disconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(connectTask.IsCompleted);
            Assert.Empty(failures);

            releaseDisconnect.TrySetResult();
            await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, disconnectCalls);
            Assert.Equal(["Setup failed: lease setup failed"], failures);
            Assert.False(module.IsActive);
            Assert.False(module.IsConnecting);
            Assert.Equal(CancellationToken.None, module.SessionToken);
        }
        finally
        {
            releaseDisconnect.TrySetResult();
            try { await connectTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* Preserve the primary test failure. */ }
        }
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_SetupRollbackInvalidated_DoesNotPublishStaleFailure(bool dispose)
    {
        using var sshMgr = new SshConnectionManager();
        var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        var disconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectCalls = 0;
        var failures = new List<string>();
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = async () =>
        {
            Interlocked.Increment(ref disconnectCalls);
            disconnectEntered.TrySetResult();
            await releaseDisconnect.Task;
        };
        module.Connected += () => throw new InvalidOperationException("stale setup failure");
        module.ConnectionFailed += failures.Add;

        var connectTask = module.ConnectAsync("192.0.2.1", "user", "password");
        try
        {
            await disconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (dispose)
                module.Dispose();
            else
                module.Disconnect();

            releaseDisconnect.TrySetResult();
            await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(failures);
            Assert.Equal(dispose ? 1 : 2, Volatile.Read(ref disconnectCalls));
            Assert.False(module.IsActive);
            Assert.False(module.IsConnecting);
        }
        finally
        {
            releaseDisconnect.TrySetResult();
            try { await connectTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* Preserve the primary test failure. */ }
            module.Dispose();
        }
    }

    [Fact]
    public async Task ConnectAsync_SetupRollbackCleanupThrows_PreservesSetupFailure()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        var failures = new List<string>();
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () =>
            throw new InvalidOperationException("cleanup failed");
        module.Connected += () => throw new InvalidOperationException("setup failed");
        module.ConnectionFailed += failures.Add;

        await module.ConnectAsync("192.0.2.1", "user", "password");

        Assert.Equal(["Setup failed: setup failed"], failures);
        Assert.False(module.IsActive);
        Assert.False(module.IsConnecting);
        Assert.Equal(CancellationToken.None, module.SessionToken);
    }

    [WinFormsFact(Timeout = 10_000)]
    public async Task RecoveryConnect_DisconnectThenManualReplacement_SerializesAndKeepsReplacementActive()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectCalls = 0;
        var concurrentCalls = 0;
        var maxConcurrentCalls = 0;
        var concurrencyGate = new object();
        var disconnectCalls = 0;
        var connectedCalls = 0;

        module._pingFunc = _ => Task.FromResult(true);
        module.DisconnectTransportAsyncForTest = () =>
        {
            Interlocked.Increment(ref disconnectCalls);
            return Task.CompletedTask;
        };
        module.ConnectTransportAsyncForTest = async (_, username, _) =>
        {
            var call = Interlocked.Increment(ref connectCalls);
            var concurrent = Interlocked.Increment(ref concurrentCalls);
            lock (concurrencyGate)
            {
                maxConcurrentCalls = Math.Max(maxConcurrentCalls, concurrent);
            }

            try
            {
                if (call == 1)
                {
                    Assert.Equal("seed", username);
                    return new SshConnectResult(true, null);
                }

                if (call == 2)
                {
                    Assert.Equal("seed", username);
                    reconnectEntered.TrySetResult();
                    await releaseReconnect.Task;
                    return new SshConnectResult(true, null);
                }

                Assert.Equal(3, call);
                Assert.Equal("replacement", username);
                Assert.Equal(2, Volatile.Read(ref disconnectCalls));
                replacementEntered.TrySetResult();
                await releaseReplacement.Task;
                return new SshConnectResult(true, null);
            }
            finally
            {
                Interlocked.Decrement(ref concurrentCalls);
            }
        };
        module.Connected += () => connectedCalls++;

        await module.ConnectAsync("192.0.2.1", "seed", "password");
        var recoveryToken = module.SessionToken;
        Assert.True(recoveryToken.CanBeCanceled);
        var recoveryTask = module.RunAutoRecoveryAsyncForTest("192.0.2.1", recoveryToken);
        Task? replacementTask = null;
        try
        {
            await reconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            module.Disconnect();
            replacementTask = module.ConnectAsync("192.0.2.2", "replacement", "password");

            Assert.Equal(2, Volatile.Read(ref connectCalls));
            Assert.False(replacementEntered.Task.IsCompleted);

            releaseReconnect.TrySetResult();
            await replacementEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseReplacement.TrySetResult();
            await Task.WhenAll(recoveryTask, replacementTask).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(3, connectCalls);
            Assert.Equal(1, maxConcurrentCalls);
            Assert.Equal(2, disconnectCalls);
            Assert.Equal(2, connectedCalls);
            Assert.True(module.IsActive);
            Assert.False(module.IsConnecting);
        }
        finally
        {
            releaseReconnect.TrySetResult();
            releaseReplacement.TrySetResult();
            try { await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (replacementTask is not null)
            {
                try { await replacementTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task RecoveryConnect_UsesUpdatedCredentialsAndPublishesReplacementSession()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        var connectCalls = new List<(string TargetIp, string Username, string Password)>();
        var connectedCalls = 0;
        module._pingFunc = _ => Task.FromResult(true);
        module.ConnectTransportAsyncForTest = (targetIp, username, password) =>
        {
            connectCalls.Add((targetIp, username, password));
            return Task.FromResult(new SshConnectResult(true, null));
        };
        module.Connected += () => connectedCalls++;

        await module.ConnectAsync("192.0.2.1", "old-user", "old-password");
        var oldSessionToken = module.SessionToken;
        Assert.True(oldSessionToken.CanBeCanceled);
        module.UpdateSavedCredentials("new-user", "new-password");

        var recoveryTask = module.RunAutoRecoveryAsyncForTest("192.0.2.1", oldSessionToken);
        await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            [
                ("192.0.2.1", "old-user", "old-password"),
                ("192.0.2.1", "new-user", "new-password"),
            ],
            connectCalls);
        Assert.Equal(2, connectedCalls);
        Assert.True(oldSessionToken.IsCancellationRequested);
        Assert.True(module.SessionToken.CanBeCanceled);
        Assert.False(module.SessionToken.IsCancellationRequested);
        Assert.True(module.IsActive);
        Assert.True(recoveryTask.IsCompletedSuccessfully);
    }

    [Fact(Timeout = 10_000)]
    public async Task RecoveryConnect_ConnectedSetupThrows_RollsBackReplacementSession()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        var connectCalls = 0;
        var connectedCalls = 0;
        var disconnectCalls = 0;
        module._pingFunc = _ => Task.FromResult(true);
        module.ConnectTransportAsyncForTest = (_, _, _) =>
        {
            connectCalls++;
            return Task.FromResult(new SshConnectResult(true, null));
        };
        module.DisconnectTransportAsyncForTest = () =>
        {
            disconnectCalls++;
            return Task.CompletedTask;
        };
        module.Connected += () =>
        {
            connectedCalls++;
            if (connectedCalls == 2)
                throw new InvalidOperationException("replacement setup failed");
        };

        await module.ConnectAsync("192.0.2.1", "user", "password");
        var oldSessionToken = module.SessionToken;

        var recoveryTask = module.RunAutoRecoveryAsyncForTest("192.0.2.1", oldSessionToken);
        await recoveryTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, connectCalls);
        Assert.Equal(2, connectedCalls);
        Assert.Equal(1, disconnectCalls);
        Assert.True(oldSessionToken.IsCancellationRequested);
        Assert.Equal(CancellationToken.None, module.SessionToken);
        Assert.False(module.IsActive);
        Assert.True(recoveryTask.IsCompletedSuccessfully);
    }

    [Fact]
    public void InitialState_HasNoConnectedSession()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);

        Assert.False(module.IsConnected);
        Assert.False(module.IsActive);
        Assert.False(module.CcsSftpAvailable);
        Assert.False(module.CcsFtpAvailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAndReset_ClearActiveRecoveryAndCcsState(bool useReset)
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, syncContext: null, CancellationToken.None);
        module._clock = new FakeTimeProvider();
        module._pingFunc = _ => Task.FromResult(false);
        var disconnectCalls = 0;
        var recoveryEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        module.ConnectTransportAsyncForTest = (_, _, _) =>
            Task.FromResult(new SshConnectResult(true, null));
        module.DisconnectTransportAsyncForTest = () =>
        {
            disconnectCalls++;
            return Task.CompletedTask;
        };
        module.RecoveryEnded += () => recoveryEnded.TrySetResult();

        var recoveryStarted = false;
        var recoveryObserved = false;
        var teardownCalled = false;
        try
        {
            await module.ConnectAsync("192.0.2.1", "user", "password");
            module.SetCcsSftpAvailable(true);
            module.SetCcsFtpAvailable(true);
            Assert.True(module.IsActive);
            Assert.True(module.CcsSftpAvailable);
            Assert.True(module.CcsFtpAvailable);
            Assert.False(module.IsAutoRecovering);

            module.StartAutoRecovery("192.0.2.1");
            recoveryStarted = true;
            Assert.True(module.IsAutoRecovering);

            teardownCalled = true;
            if (useReset)
                module.Reset();
            else
                module.Disconnect();
            await recoveryEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            recoveryObserved = true;

            Assert.False(module.IsActive);
            Assert.False(module.IsAutoRecovering);
            Assert.False(module.CcsSftpAvailable);
            Assert.False(module.CcsFtpAvailable);
            Assert.Equal(1, disconnectCalls);
        }
        finally
        {
            if (!teardownCalled) module.Disconnect();
            if (recoveryStarted && !recoveryObserved)
            {
                try { await recoveryEnded.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { /* Preserve the primary test failure. */ }
            }
        }
    }

    [Fact]
    public void SessionToken_DefaultIsNone()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);

        Assert.Equal(CancellationToken.None, module.SessionToken);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeCcsSftpAsync_ExposedForFtpButton()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        using var refusedPort = BindNonListeningLoopbackSocket();

        bool result = await module.ProbeCcsSftpAsync(GetBoundPort(refusedPort), 500);
        Assert.False(result);
    }

    [Fact(Timeout = 10_000)]
    public async Task ProbeCcsFtpAsync_ExposedForFtpButton()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        using var refusedPort = BindNonListeningLoopbackSocket();

        bool result = await module.ProbeCcsFtpAsync(GetBoundPort(refusedPort), 500);
        Assert.False(result);
    }

    [Fact]
    public async Task EnsureCcsHostKeyTrustedAsync_UsesLoopbackCcsPortAndIdentity()
    {
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, SynchronizationContext.Current, CancellationToken.None);
        var identity = SshHostKeyIdentity.ForCcsTunnel("127.0.0.1", 45678, "tab123", "TAIL-1");
        bool called = false;

        sshMgr.EnsureHostKeyTrustedOnPortOnceForTest = (host, port, username, password, attemptIdentity, _, source) =>
        {
            called = true;
            Assert.Equal("127.0.0.1", host);
            Assert.Equal(45678, port);
            Assert.Equal("ccs", username);
            Assert.Equal("pass", password);
            Assert.Same(identity, attemptIdentity);
            Assert.Equal("ccs-shell", source);
            return (true, string.Empty, null);
        };

        var result = await module.EnsureCcsHostKeyTrustedAsync(
            "ccs", "pass", 45678u, identity, "ccs-shell");

        Assert.True(result.Success);
        Assert.True(called);
    }

    private static Socket BindNonListeningLoopbackSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static uint GetBoundPort(Socket socket) =>
        checked((uint)((IPEndPoint)socket.LocalEndPoint!).Port);
    // 2026-09-09 (v7.10.0): the connect path used to raise Connected inline on
    // whatever thread the transport await resumed on. With an asynchronously
    // completing transport that is a pool thread, so UI-facing handlers ran off
    // the owning context. These two tests pin the marshaling.
    [Fact(Timeout = 10_000)]
    public async Task ConnectAsync_AsynchronousTransport_RaisesConnectedOnTheOwningContext()
    {
        var owner = new PumpingSyncContext();
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, owner, CancellationToken.None);
        // Completing asynchronously is the whole point: Task.Yield forces a real
        // suspension so the continuation lands off the owning context.
        module.ConnectTransportAsyncForTest = async (_, _, _) =>
        {
            await Task.Yield();
            return new SshConnectResult(true, null);
        };
        SynchronizationContext? observed = null;
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        module.Connected += () =>
        {
            observed = SynchronizationContext.Current;
            raised.TrySetResult();
        };

        await module.ConnectAsync("192.0.2.1", "user", "pass");
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(owner, observed);
        Assert.True(owner.PostCount > 0, "Connected must be marshalled through the owning context, not raised inline.");
    }

    [Fact(Timeout = 10_000)]
    public async Task ConnectAsync_SetupFailureOnTheOwningContext_StillReportsConnectionFailed()
    {
        using var owner = new PumpingSyncContext();
        using var sshMgr = new SshConnectionManager();
        using var module = new SshModule(sshMgr, owner, CancellationToken.None);
        module.ConnectTransportAsyncForTest = async (_, _, _) =>
        {
            await Task.Yield();
            return new SshConnectResult(true, null);
        };
        // A handler that throws is how the real lease allocation fails; the
        // rollback depends on that exception reaching the connect frame even
        // though the handler now runs on the owning context.
        module.Connected += () => throw new InvalidOperationException("lease boom");
        var failures = new List<string>();
        module.ConnectionFailed += failures.Add;

        await module.ConnectAsync("192.0.2.1", "user", "pass");

        // ConnectAsync queues the failure notification before returning. Drain
        // the owner's FIFO before inspecting the exact notification count.
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Post(_ => drained.TrySetResult(), null);
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var failure = Assert.Single(failures);
        Assert.Contains("lease boom", failure, StringComparison.Ordinal);
    }

    // A SynchronizationContext that runs posted callbacks on a dedicated thread
    // and installs itself as Current while they run — the part of
    // WindowsFormsSynchronizationContext the marshaling contract depends on.
    private sealed class PumpingSyncContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
        private readonly Thread _pump;
        private int _postCount;

        public PumpingSyncContext()
        {
            _pump = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var work in _queue.GetConsumingEnumerable())
                {
                    try { work(); } catch { /* mirrors PostToUi swallowing handler faults */ }
                }
            })
            { IsBackground = true };
            _pump.Start();
        }

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            _queue.Add(() => d(state));
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public void Dispose() => _queue.CompleteAdding();
    }
}
