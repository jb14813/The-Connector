namespace TheConnectorApp.NativeShell.Companion;

// A context owns this host. UI callers cancel only their own presentation wait.
internal sealed class ShellCompanionHost : IAsyncDisposable
{
    private readonly ConnectionContext context;
    private readonly ShellSessionOwner owner;
    private readonly TerminalCompanionLauncher launcher;
    private readonly bool isCcs;
    private readonly Guid contextId = Guid.NewGuid();
    private readonly object gate = new();
    private readonly HashSet<Attempt> attempts = [];
    private Attempt? current;
    private ShellCompanionStopReason? revoked;

    public ShellCompanionHost(ConnectionContext context, ShellSessionOwner owner, TerminalCompanionLauncher launcher, bool isCcs = false)
    {
        ArgumentNullException.ThrowIfNull(context); ArgumentNullException.ThrowIfNull(owner); ArgumentNullException.ThrowIfNull(launcher);
        this.context = context; this.owner = owner; this.launcher = launcher;
        this.isCcs = isCcs;
    }

    public async Task PresentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Attempt attempt;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(revoked is not null, this);
            if (current is null)
            {
                current = new(); attempts.Add(current);
                attempt = current;
                _ = RunAttemptAsync(attempt);
            }
            else attempt = current;
        }
        var broker = await attempt.Launched.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await broker.PresentAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Revoke(ShellCompanionStopReason reason)
    {
        lock (gate)
        {
            revoked ??= reason;
            foreach (var attempt in attempts)
            {
                attempt.Broker?.Revoke(revoked.Value);
                // Only launch/authentication uses this token, never running pipe I/O.
                attempt.LaunchCancellation.Cancel();
            }
        }
    }

    private async Task RunAttemptAsync(Attempt attempt)
    {
        ShellCompanionProcess? process = null;
        Task? brokerRun = null;
        try
        {
            var launchId = Guid.NewGuid();
            // The bounded display label changes; launch/session authority does not.
            var displayTail = isCcs ? $"CCS: {context.Tail}" : context.Tail;
            process = await launcher.StartAsync(contextId, launchId, displayTail, context.TargetIp, attempt.LaunchCancellation.Token).ConfigureAwait(false);
            ShellBroker broker;
            lock (gate)
            {
                broker = attempt.Broker = new(context, contextId, launchId, owner);
                if (revoked is not null) broker.Revoke(revoked.Value);
                brokerRun = broker.RunAsync(process.Pipe, CancellationToken.None);
                attempt.Launched.TrySetResult(broker);
            }
            await Task.WhenAny(broker.Revoked, process.Pipe.Completion).ConfigureAwait(false);
            broker.Revoke(ShellCompanionStopReason.PipeFailed);
            lock (gate) { if (ReferenceEquals(current, attempt)) current = null; }
            await process.StopAsync(broker.StopReason, broker.Quiesced).ConfigureAwait(false);
            await brokerRun.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            attempt.Launched.TrySetException(new IOException("Shell companion could not be started.", e));
        }
        finally
        {
            attempt.Broker?.Revoke(ShellCompanionStopReason.LaunchFailed);
            lock (gate) { if (ReferenceEquals(current, attempt)) current = null; }
            Exception? cleanupFailure = null;
            try
            {
                if (process is not null)
                    await process.StopAsync(attempt.Broker?.StopReason ?? revoked ?? ShellCompanionStopReason.LaunchFailed,
                        attempt.Broker?.Quiesced ?? Task.CompletedTask).ConfigureAwait(false);
            }
            catch (Exception e) { cleanupFailure = e; }
            try { if (brokerRun is not null) await brokerRun.ConfigureAwait(false); }
            catch (Exception e) { cleanupFailure ??= e; }
            finally
            {
                lock (gate) { attempts.Remove(attempt); attempt.LaunchCancellation.Dispose(); }
                if (cleanupFailure is null) attempt.Completed.TrySetResult();
                else
                {
                    attempt.Completed.TrySetException(new IOException("Shell companion cleanup failed.", cleanupFailure));
                    _ = attempt.Completed.Task.Exception; // also observed if no caller still awaits this retired attempt
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Revoke(ShellCompanionStopReason.UserClosed);
        Task[] cleanup;
        lock (gate) cleanup = attempts.Select(a => a.Completed.Task).ToArray();
        await Task.WhenAll(cleanup).ConfigureAwait(false);
    }

    private sealed class Attempt
    {
        internal readonly CancellationTokenSource LaunchCancellation = new();
        internal readonly TaskCompletionSource<ShellBroker> Launched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ShellBroker? Broker;
    }
}
