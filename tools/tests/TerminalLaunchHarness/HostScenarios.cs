using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Reflection;
using TheConnectorApp;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;
using TheConnectorApp.Tests.NativeShell;

internal static class HostScenarios
{
    internal static async Task<int> RunAsync(string fixture)
    {
        if (Path.GetFileNameWithoutExtension(fixture) == "host-adapter-capacity-late-refusal")
            return await CapacityRefusalScenario.RunLateAsync(fixture);
        if (Path.GetFileNameWithoutExtension(fixture) == "host-adapter-capacity-refusal")
            return await CapacityRefusalScenario.RunAsync(fixture);
        if (Path.GetFileNameWithoutExtension(fixture).StartsWith("host-adapter-capacity", StringComparison.Ordinal))
            return await CapacityScenario.RunAsync(fixture);
        if (Path.GetFileNameWithoutExtension(fixture) == "host-adapter-identity-boundaries")
            return await IdentityBoundaryScenario.RunAsync(fixture);
        if (Path.GetFileNameWithoutExtension(fixture).StartsWith("host-adapter-identity", StringComparison.Ordinal))
            return await HostIdentityScenario.RunAsync(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var closeGate = new ManualResetEventSlim();
        using var openGate = new ManualResetEventSlim();
        var mode = Path.GetFileNameWithoutExtension(fixture);
        var adapter = mode.StartsWith("host-adapter", StringComparison.Ordinal);
        var adapterEnd = mode is "host-adapter-eof" or "host-adapter-read-error";
        var pendingCancel = mode == "host-adapter-pending-cancel";
        var adapterInvalidate = mode == "host-adapter-invalidate";
        var adapterStop = mode == "host-adapter-shared-stop";
        var source = new ControlledShellSource { CloseGate = mode == "host-relaunch" ? closeGate : null, OpenGate = pendingCancel ? openGate : null };
        await using var owner = new ShellSessionOwner(source);
        await using var host = new ShellCompanionHost(new ConnectionContext(), owner, new TerminalCompanionLauncher());
        string? failure = null;
        double shutdownSeconds = 0;
        try
        {
            using var caller = new CancellationTokenSource();
            var canceled = host.PresentAsync(caller.Token);
            var presentations = Enumerable.Range(0, 12).Select(_ => host.PresentAsync(deadline.Token)).ToArray();
            caller.Cancel();
            try { await canceled; throw new InvalidOperationException("Caller cancellation did not cancel its wait."); }
            catch (OperationCanceledException) { }
            await Task.WhenAll(presentations);
            var allocation = mode.StartsWith("host-endpoint-open-allocation-", StringComparison.Ordinal);
            if (!allocation)
                await Until(() => source.OpenCalls == (mode == "host-endpoint-close" || (adapter && !pendingCancel) ? 2 : 1), deadline.Token);
            await Until(() => File.Exists(fixture + ".ready"), deadline.Token);
            if (allocation)
            {
                if (!File.Exists(fixture + ".allocation") || source.OpenCalls != 1 || owner.ReservedCount != 1 ||
                    source.Channels.Single().InitialSize != (80, 24))
                    throw new InvalidOperationException($"Failed RequestOpen left an orphan: opens={source.OpenCalls}, reserved={owner.ReservedCount}; expected only the successful 80x24 sentinel.");
            }
            if (mode is "host-endpoint-eof" or "host-endpoint-read-error" or "host-endpoint-input-limit")
            {
                if (mode != "host-endpoint-input-limit")
                {
                    source.Channels[0].Feed(Encoding.UTF8.GetBytes(new string('x', 40000) + "\0😀"));
                    source.Channels[0].Finish(mode == "host-endpoint-read-error");
                }
                await Until(() => File.Exists(fixture + ".ended") && File.Exists(fixture + ".done"), deadline.Token);
                if (File.ReadAllText(fixture + ".ended") != "exact" || source.Channels[0].WrittenText.Length != 0)
                    throw new InvalidOperationException("Native endpoint end/input-limit behavior differed.");
            }
            if (pendingCancel)
            {
                await source.OpenEntered.Task.WaitAsync(deadline.Token);
                File.WriteAllText(fixture + ".cancel", "cancel");
                await Until(() => File.Exists(fixture + ".closed"), deadline.Token);
                if (owner.ReservedCount != 1 || source.Channels.Count != 0)
                    throw new InvalidOperationException("Pending physical reservation was released before construction completed.");
                openGate.Set();
                await Until(() => source.Channels.Count == 1 && source.Channels[0].DisposeCount == 1 && owner.ReservedCount == 0, deadline.Token);
                File.WriteAllText(fixture + ".released", "physical-cleanup-complete");
                await Until(() => File.Exists(fixture + ".done"), deadline.Token);
                if (source.OpenCalls != 1 || source.Channels[0].WrittenText.Length != 0)
                    throw new InvalidOperationException("Canceled adapter revived or wrote input.");
                File.WriteAllText(fixture + ".accepted", "accepted");
            }
            if (adapterEnd)
            {
                source.Channels[0].Feed(Encoding.UTF8.GetBytes("parsed" + new string('x', 40000) + "\0😀tail"));
                source.Channels[0].Finish(mode == "host-adapter-read-error");
                source.Channels[1].Feed(Encoding.UTF8.GetBytes("other"));
                await Until(() => File.Exists(fixture + ".done") && File.Exists(fixture + ".other"), deadline.Token);
                await Until(() => source.Channels[1].WrittenText == "still-live", deadline.Token);
                if (source.OpenCalls != 2 || source.Channels[0].WrittenText.Length != 0 ||
                    File.ReadAllText(fixture + ".peer-module") != File.ReadAllText(fixture + ".core-module"))
                    throw new InvalidOperationException("Actual adapter final drain/Ended authority/module mismatch.");
                File.WriteAllText(fixture + ".accepted", "accepted");
            }
            if (mode == "host-endpoint-close" || (adapter && !adapterEnd && !pendingCancel))
            {
                var parseOutput = adapter && mode != "host-adapter-state-close";
                var expectedResponse = parseOutput ? "\x1b[1;7R" : "";
                source.Channels[0].Feed(Encoding.UTF8.GetBytes((parseOutput ? "parsed\x1b[6n" : "") + new string('x', 40000)));
                source.Channels[1].Feed(Encoding.UTF8.GetBytes("other"));
                var attempts = (System.Collections.IEnumerable)typeof(ShellCompanionHost).GetField("attempts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                var attempt = attempts.Cast<object>().Single();
                var broker = (ShellBroker)attempt.GetType().GetField("Broker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(attempt)!;
                var records = (System.Collections.IList)typeof(ShellBroker).GetField("records", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(broker)!;
                var record = records[0]!; // both records exist; no close is allowed until .canclose
                var credit = (ShellCreditWindow)record.GetType().GetField("Credit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(record)!;
                var creditGate = typeof(ShellCreditWindow).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(credit)!;
                int Units() { lock (creditGate) return (int)typeof(ShellCreditWindow).GetField("_units", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(credit)!; }
                ulong Acknowledged() { lock (creditGate) return (ulong)typeof(ShellCreditWindow).GetField("_acknowledged", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(credit)!; }
                await Until(() => Units() == 32768, deadline.Token);
                await Until(() => File.Exists(fixture + ".other"), deadline.Token);
                if (adapter)
                {
                    await Until(() => File.Exists(fixture + (parseOutput ? ".parsed" : ".state-blocked")) && source.Channels[0].WrittenText == expectedResponse, deadline.Token);
                    await Until(() => source.Channels[0].Resizes.Contains((101, 31)), deadline.Token);
                    if (source.Channels[0].InitialSize != (80, 24)) throw new InvalidOperationException("Initial layout resizes were not coalesced.");
                    if (File.ReadAllText(fixture + ".peer-module") != File.ReadAllText(fixture + ".core-module"))
                        throw new InvalidOperationException("Peer/core did not resolve the same fixture DLL.");
                }
                if (Acknowledged() != 0) throw new InvalidOperationException("Blocked native consumer minted output credit.");
                if (adapterInvalidate)
                {
                    source.Available = false;
                    source.ReplaceTransport();
                    await Task.WhenAll(source.Channels.Select(c => c.CloseEntered.Task)).WaitAsync(deadline.Token);
                }
                File.WriteAllText(fixture + ".canclose", "close");
                if (adapterStop)
                {
                    File.WriteAllText(fixture + ".stop", "stop");
                    await Until(() => File.Exists(fixture + ".stop-entered"), deadline.Token);
                    if (File.Exists(fixture + ".stop-quiesced")) throw new InvalidOperationException("Shared Stop joined while adapter callback remained blocked.");
                }
                // Native Stop cancels I/O but retains the pipe handle until its
                // owner dies. Do not wait for server EOF before releasing the
                // callback whose join is deliberately holding that owner alive.
                if (!adapterStop) await source.Channels[0].CloseEntered.Task.WaitAsync(deadline.Token);
                if (adapterInvalidate) await Until(() => File.Exists(fixture + ".native-invalidated"), deadline.Token);
                if (File.Exists(fixture + ".closed")) throw new InvalidOperationException("Close returned with pending callback.");
                File.WriteAllText(fixture + ".release", "release");
                await Until(() => File.Exists(fixture + ".done"), deadline.Token);
                if (adapterStop)
                {
                    await Until(() => File.Exists(fixture + ".stop-quiesced"), deadline.Token);
                    if (File.ReadAllText(fixture + ".stop-quiesced") != "joined-after-callback")
                        throw new InvalidOperationException("Shared join returned before actual callback release/return boundary.");
                }
                if (adapterInvalidate && !File.Exists(fixture + ".native-ended"))
                    throw new InvalidOperationException("First native adapter did not end before explicit Close.");
                if (adapterInvalidate || adapterStop)
                {
                    if (source.Channels[1].WrittenText.Length != 0 || source.OpenCalls != 2)
                        throw new InvalidOperationException("Revoked adapter recovered input or reopened.");
                }
                else await Until(() => source.Channels[1].WrittenText == "still-live", deadline.Token);
                if (Acknowledged() != 0 || source.Channels[0].WrittenText != expectedResponse)
                    throw new InvalidOperationException("Retired output/input regained authority.");
                if (adapter) File.WriteAllText(fixture + ".accepted", "accepted");
            }
            if (mode == "host-endpoint-invalidate")
            {
                source.Available = false;
                source.ReplaceTransport();
                await Until(() => File.Exists(fixture + ".invalidated"), deadline.Token);
                await Until(() => owner.ReservedCount == 0, deadline.Token);
                if (source.OpenCalls != 1 || source.Channels[0].WrittenText.Length != 0)
                    throw new InvalidOperationException("Ended native session replayed or reopened itself.");
                source.Available = true;
                source.ReplaceTransport();
                owner.NotifyTransportAvailable();
                await Until(() => File.Exists(fixture + ".reopened"), deadline.Token);
                if (source.OpenCalls != 2 || source.Channels[1].InitialSize != (90, 30))
                    throw new InvalidOperationException("Fresh native association was not independently opened.");
            }
            if (mode == "host-endpoint-stream")
            {
                var expectedInput = new string('i', 4095) + "😀\0";
                source.Channels[0].Feed(Encoding.UTF8.GetBytes(new string('x', 40000) + "\0😀"));
                await Until(() => source.Channels[0].WrittenText == expectedInput, deadline.Token);
                await Until(() => source.Channels[0].Resizes.Contains((101, 31)), deadline.Token);
                await Until(() => File.Exists(fixture + ".output"), deadline.Token);
                if (File.ReadAllText(fixture + ".output") != "exact") throw new InvalidOperationException("Native output consumer mismatch.");
            }
            if (mode == "host-relaunch")
            {
                await source.Channels[0].CloseEntered.Task.WaitAsync(deadline.Token);
                if (!owner.IsAvailable || owner.ReservedCount != 1) throw new InvalidOperationException("Companion failure invalidated owner.");
                await host.PresentAsync(deadline.Token);
                await Until(() => source.OpenCalls == 2, deadline.Token);
                if (owner.ReservedCount != 2) throw new InvalidOperationException("Old physical reservation was released early.");
                closeGate.Set();
            }
            if (mode == "host-blocked-writer")
            {
                source.Channels[0].Feed(Encoding.UTF8.GetBytes(new string('x', 65536)));
                await Until(() => source.Channels.Count == 1, deadline.Token);
                await Task.Delay(250, deadline.Token); // peer deliberately stops all reads after Ready
            }
            var watch = Stopwatch.StartNew();
            host.Revoke(ShellCompanionStopReason.ContextRemoved);
            if (mode == "host-blocked-writer")
            {
                // Fixture-only observation: prove this is a blocked broker writer,
                // not merely an idle peer that ignores the final close frame.
                var attempts = (System.Collections.IEnumerable)typeof(ShellCompanionHost)
                    .GetField("attempts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                var attempt = attempts.Cast<object>().Single();
                var broker = (ShellBroker)attempt.GetType().GetField("Broker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(attempt)!;
                await Task.Delay(100, deadline.Token);
                if (broker.Quiesced.IsCompleted) throw new InvalidOperationException("Fixture did not block the actual broker writer.");
            }
            await host.DisposeAsync().AsTask().WaitAsync(deadline.Token);
            shutdownSeconds = watch.Elapsed.TotalSeconds;
            if (shutdownSeconds > 3.5) throw new InvalidOperationException("Shared two-second shutdown budget exceeded.");
            if (owner.IsAvailable == adapterInvalidate || owner.ReservedCount != 0 || source.Channels.Any(c => c.DisposeCount != 1))
                throw new InvalidOperationException("Owned session cleanup/isolation failed.");
            var childId = int.Parse(File.ReadAllText(fixture + ".ready"), System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                using var child = Process.GetProcessById(childId);
                if (!child.HasExited) throw new InvalidOperationException("Host returned before its actual child exited.");
            }
            catch (ArgumentException) { } // process is already reaped
            if (mode != "host-blocked-writer" && !adapterStop && File.ReadAllText(fixture + ".reason").Trim() != "2")
                throw new InvalidOperationException("Wrong or duplicate CloseCompanion reason.");
        }
        catch (Exception e) { failure = e.ToString(); }
        finally { closeGate.Set(); openGate.Set(); if (adapter) File.WriteAllText(fixture + ".release", "finally-release"); }
        Console.WriteLine(JsonSerializer.Serialize(new { mode, source.OpenCalls, shutdownSeconds, failure,
            disposed = source.Channels.Select(c => c.DisposeCount).ToArray() }));
        return failure is null ? 0 : 1;
    }

    private static async Task Until(Func<bool> predicate, CancellationToken cancellation)
    { while (!predicate()) await Task.Delay(10, cancellation); }
}
