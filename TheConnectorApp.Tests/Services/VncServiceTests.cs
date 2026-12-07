using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

[Collection("PortBinding")]
public sealed class VncServiceTests
{
    [Fact]
    public async Task IsVncRespondingAsync_ValidRfbGreeting_ReturnsTrue()
    {
        await using var server = StartSingleResponseServer("RFB 003.008\n");
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);

        var result = await service.IsVncRespondingAsync((uint)server.Port);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(result);
    }

    [Fact]
    public async Task IsVncRespondingAsync_NonRfbGreeting_ReturnsFalse()
    {
        await using var server = StartSingleResponseServer("HTTP/1.1 200");
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);

        var result = await service.IsVncRespondingAsync((uint)server.Port);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(result);
    }

    [Fact]
    public async Task IsVncRespondingAsync_BoundNonListeningPort_ReturnsFalse()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = (uint)((IPEndPoint)socket.LocalEndPoint!).Port;
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);

        var result = await service.IsVncRespondingAsync(port);

        Assert.False(result);
    }

    [Fact]
    public async Task EnsureVncServerAsync_AlreadyResponding_TracksReadyStateChanges()
    {
        await using var server = StartSingleResponseServer("RFB 003.008\n");
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);
        var readyChangedCount = 0;
        service.ReadyChanged += () => readyChangedCount++;

        await service.EnsureVncServerAsync((uint)server.Port);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(service.IsReady);
        Assert.Equal(1, readyChangedCount);

        service.Reset();
        service.Reset();

        Assert.False(service.IsReady);
        Assert.Equal(2, readyChangedCount);
    }

    [Fact]
    public async Task EnsureVncServerAsync_PreCanceledToken_ThrowsWithoutChangingReadyState()
    {
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.EnsureVncServerAsync(1, cancellation.Token));

        Assert.False(service.IsReady);
    }

    [Fact(Timeout = 10000)]
    public async Task EnsureVncServerAsync_ResetWhileInitialProbePending_DropsStaleSuccess()
    {
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeVncCommandRunner("tab-a");
        var service = new VncService(
            runner,
            async (_, _, _, ct) =>
            {
                probeEntered.TrySetResult();
                return await releaseProbe.Task.WaitAsync(ct);
            },
            (_, _) => Task.CompletedTask);
        var readyChangedCount = 0;
        service.ReadyChanged += () => readyChangedCount++;
        var ensureTask = service.EnsureVncServerAsync(5901);

        try
        {
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            service.Reset();
            releaseProbe.TrySetResult(true);
            await ensureTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(service.IsReady);
            Assert.Equal(0, readyChangedCount);
            Assert.Empty(runner.Commands);
        }
        finally
        {
            releaseProbe.TrySetResult(false);
            await ObserveForCleanupAsync(ensureTask);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task IsVncRespondingAsync_CanceledDuringRead_ThrowsWithCallerToken()
    {
        await using var server = StartSilentServer();
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);
        using var cancellation = new CancellationTokenSource();
        var probeTask = service.IsVncRespondingAsync((uint)server.Port, cancellation.Token);

        await server.Accepted.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            () => probeTask.WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact(Timeout = 10000)]
    public async Task IsVncRespondingAsync_SilentServerReadTimesOut_ReturnsFalse()
    {
        await using var server = StartSilentServer();
        using var sshManager = new SshConnectionManager();
        var service = new VncService(sshManager);
        var probeTask = service.IsVncRespondingAsync((uint)server.Port);

        await server.Accepted.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(await probeTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact(Timeout = 10000)]
    public async Task EnsureVncServerAsync_StartsServerAndPollsUntilRfbResponds()
    {
        const uint port = 5901;
        var probeCalls = new List<(uint Port, int Attempt, string? Slug)>();
        var delays = new List<TimeSpan>();
        var runner = new FakeVncCommandRunner("tab-a")
        {
            Result = (true, string.Empty, "started"),
        };
        var service = new VncService(
            runner,
            (actualPort, attempt, slug, _) =>
            {
                probeCalls.Add((actualPort, attempt, slug));
                return Task.FromResult(attempt == 2);
            },
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        var readyChangedCount = 0;
        service.ReadyChanged += () => readyChangedCount++;

        await service.EnsureVncServerAsync(port);

        Assert.True(service.IsReady);
        Assert.Equal(1, readyChangedCount);
        Assert.Equal(
            new (uint Port, int Attempt, string? Slug)[]
            {
                (port, 0, "tab-a"),
                (port, 1, "tab-a"),
                (port, 2, "tab-a"),
            },
            probeCalls);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500) }, delays);
        Assert.Equal(
            new[]
            {
                "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin; " +
                "vncserver -localhost yes :1",
            },
            runner.Commands);
    }

    // 2026-09-11 (v8.0.1): a copy station's VNC button connects straight to the
    // station on 5901, so the server Connect starts there must listen on the
    // network rather than only on the station itself.
    [Fact(Timeout = 10000)]
    public async Task EnsureVncServerAsync_ListenOnNetwork_StartsServerWithoutLocalhostOnly()
    {
        var runner = new FakeVncCommandRunner("tab-copy")
        {
            Result = (true, string.Empty, "started"),
        };
        var service = new VncService(
            runner,
            // Not responding before the start, responding on the first poll after it.
            (_, attempt, _, _) => Task.FromResult(attempt == 1),
            (_, _) => Task.CompletedTask);

        await service.EnsureVncServerAsync(5901, listenOnNetwork: true);

        Assert.True(service.IsReady);
        Assert.Equal(
            new[]
            {
                "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin; " +
                "vncserver :1",
            },
            runner.Commands);
    }

    [Fact(Timeout = 10000)]
    public async Task EnsureVncServerAsync_ResetWhileStartCommandPending_DoesNotPollOrRestoreReady()
    {
        var commandEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommand = new TaskCompletionSource<(bool Success, string Error, string Output)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCalls = 0;
        var runner = new FakeVncCommandRunner("tab-a")
        {
            RunCommand = async (_, ct) =>
            {
                commandEntered.TrySetResult();
                return await releaseCommand.Task.WaitAsync(ct);
            },
        };
        var service = new VncService(
            runner,
            (_, _, _, _) => Task.FromResult(Interlocked.Increment(ref probeCalls) > 1),
            (_, _) => Task.CompletedTask);
        var ensureTask = service.EnsureVncServerAsync(5901);

        try
        {
            await commandEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            service.Reset();
            releaseCommand.TrySetResult((true, string.Empty, "started"));
            await ensureTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(service.IsReady);
            Assert.Equal(1, probeCalls);
            Assert.Single(runner.Commands);
            Assert.Single(runner.CommandTokens);
            Assert.True(runner.CommandTokens[0].IsCancellationRequested);
        }
        finally
        {
            releaseCommand.TrySetResult((false, "cleanup", string.Empty));
            await ObserveForCleanupAsync(ensureTask);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task EnsureVncServerAsync_ResetCannotFinishBeforeCommandInitiationCommits()
    {
        using var commandEntered = new ManualResetEventSlim();
        using var releaseCommand = new ManualResetEventSlim();
        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeVncCommandRunner("tab-a")
        {
            RunCommand = (_, _) =>
            {
                commandEntered.Set();
                Assert.True(releaseCommand.Wait(TimeSpan.FromSeconds(3)), "Timed out releasing command initiation.");
                return Task.FromResult((true, string.Empty, "started"));
            },
        };
        var service = new VncService(
            runner,
            (_, _, _, _) => Task.FromResult(false),
            (_, _) => Task.CompletedTask);
        var ensureTask = Task.Run(() => service.EnsureVncServerAsync(5901));
        Task? resetTask = null;

        try
        {
            Assert.True(commandEntered.Wait(TimeSpan.FromSeconds(3)), "Command initiation was not entered.");
            resetTask = Task.Run(() =>
            {
                resetStarted.TrySetResult();
                service.Reset();
            });
            await resetStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(resetTask.IsCompleted);

            releaseCommand.Set();
            await resetTask.WaitAsync(TimeSpan.FromSeconds(3));
            await ensureTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(service.IsReady);
            Assert.Single(runner.Commands);
        }
        finally
        {
            releaseCommand.Set();
            service.Reset();
            if (resetTask is not null)
                await ObserveForCleanupAsync(resetTask);
            await ObserveForCleanupAsync(ensureTask);
        }
    }

    [Fact]
    public async Task EnsureVncServerAsync_NeverResponds_UsesTwentyBoundedPolls()
    {
        var attempts = new List<int>();
        var delayCount = 0;
        var runner = new FakeVncCommandRunner("tab-a")
        {
            Result = (false, "permission denied", string.Empty),
        };
        var service = new VncService(
            runner,
            (_, attempt, _, _) =>
            {
                attempts.Add(attempt);
                return Task.FromResult(false);
            },
            (delay, _) =>
            {
                Assert.Equal(TimeSpan.FromMilliseconds(500), delay);
                delayCount++;
                return Task.CompletedTask;
            });

        await service.EnsureVncServerAsync(5901);

        Assert.False(service.IsReady);
        Assert.Equal(Enumerable.Range(0, 21), attempts);
        Assert.Equal(20, delayCount);
        Assert.Single(runner.Commands);
    }

    private static SingleResponseServer StartSingleResponseServer(string response)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var responseBytes = Encoding.ASCII.GetBytes(response);

            async Task ServeAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await client.GetStream().WriteAsync(responseBytes, timeout.Token);
            }

            return new SingleResponseServer(listener, port, ServeAsync());
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    private static SilentServer StartSilentServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        CancellationTokenSource? stopSource = null;
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ownedStopSource = stopSource = new CancellationTokenSource();

            async Task ServeAsync()
            {
                using var client = await listener.AcceptTcpClientAsync(ownedStopSource.Token);
                accepted.TrySetResult();
                var buffer = new byte[1];
                while (await client.GetStream().ReadAsync(buffer, ownedStopSource.Token) > 0)
                {
                    // Remain silent until the probe closes or fixture cleanup cancels.
                }
            }

            return new SilentServer(listener, port, accepted.Task, ServeAsync(), ownedStopSource);
        }
        catch
        {
            try { stopSource?.Cancel(); } catch { }
            stopSource?.Dispose();
            listener.Stop();
            throw;
        }
    }

    private static async Task ObserveForCleanupAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Preserve the assertion/setup failure that triggered cleanup.
        }
    }

    private sealed class FakeVncCommandRunner(string? tabSlug) : IVncCommandRunner
    {
        public string? TabSlug { get; } = tabSlug;
        public List<string> Commands { get; } = new();
        public List<CancellationToken> CommandTokens { get; } = new();
        public (bool Success, string Error, string Output) Result { get; set; } =
            (true, string.Empty, string.Empty);
        public Func<string, CancellationToken, Task<(bool Success, string Error, string Output)>>? RunCommand { get; set; }

        public Task<(bool Success, string Error, string Output)> RunCommandAsync(
            string command,
            string? input = null,
            CancellationToken ct = default)
        {
            Assert.Null(input);
            Commands.Add(command);
            CommandTokens.Add(ct);
            return RunCommand?.Invoke(command, ct) ?? Task.FromResult(Result);
        }
    }

    private sealed record SingleResponseServer(TcpListener Listener, int Port, Task Completion) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Listener.Stop();
            try
            {
                await Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The fixture's bounded accept/write deadline expired during cleanup.
            }
            catch (SocketException)
            {
                // Stopping the listener aborts a pending accept on Windows.
            }
            catch (ObjectDisposedException)
            {
                // The listener was stopped before the accept completed.
            }
        }
    }

    private sealed record SilentServer(
        TcpListener Listener,
        int Port,
        Task Accepted,
        Task Completion,
        CancellationTokenSource StopSource) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            StopSource.Cancel();
            Listener.Stop();
            try
            {
                await Completion.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Fixture cleanup canceled a pending accept/read.
            }
            catch (SocketException)
            {
                // Stopping the listener aborts a pending accept/read on Windows.
            }
            catch (ObjectDisposedException)
            {
                // The listener/client closed while cleanup was observing the task.
            }
            finally
            {
                StopSource.Dispose();
            }
        }
    }
}
