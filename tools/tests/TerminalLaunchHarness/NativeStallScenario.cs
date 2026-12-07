using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TheConnectorApp.NativeShell.Companion;

internal static class NativeStallScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string? failure = null;
        int childId = 0, oppositeInputs = 0, oppositeOutputs = 0;
        bool idleAlive = false;
        var closedAt = new Dictionary<ulong, double>();
        var clock = new Stopwatch();
        try
        {
            await using var child = await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", timeout.Token);
            childId = child.ChildId;
            var pipe = child.Pipe;
            await pipe.WriteAsync(new(ShellFrameKind.Availability, 8, pipe.LaunchId, Guid.Empty, 1, 0, 0, 0), new byte[] {1,0,0,0,0,0,0,0}, timeout.Token);
            var sessions = new Dictionary<ulong, ShellFrameHeader>();
            for (int index = 0; index < 3; ++index)
            {
                var request = await pipe.ReadAsync(timeout.Token);
                if (request.Header.Kind != ShellFrameKind.OpenRequest || request.Header.OpenRequestId != (ulong)index+1)
                    throw new InvalidOperationException("Expected three sequential real native requests.");
                var identity = request.Header with { SessionId = Guid.NewGuid(), PayloadLength = 0 };
                sessions.Add(identity.OpenRequestId, identity);
                await pipe.WriteAsync(identity with { Kind = ShellFrameKind.OpenResult, PayloadLength = 4 }, new byte[4], timeout.Token);
                await pipe.WriteAsync(identity with { Kind = ShellFrameKind.SessionReady }, ReadOnlyMemory<byte>.Empty, timeout.Token);
            }
            clock.Start();
            await pipe.WriteAsync(sessions[2] with { Kind = ShellFrameKind.OutputText, PayloadLength = 14, TextOffset = 7 }, Encoding.Unicode.GetBytes("blocked"), timeout.Token);
            Task<ShellFrame> read = pipe.ReadAsync(timeout.Token);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
            var tick = timer.WaitForNextTickAsync(timeout.Token).AsTask();
            ulong outputOffset = 0, consumed = 0;
            bool heldInput = false;
            while (!idleAlive)
            {
                if (await Task.WhenAny(read, tick) == tick)
                {
                    if (!closedAt.ContainsKey(1) && outputOffset == consumed)
                    {
                        await pipe.WriteAsync(sessions[1] with { Kind = ShellFrameKind.OutputText, PayloadLength = 2, TextOffset = ++outputOffset }, Encoding.Unicode.GetBytes("p"), timeout.Token);
                        ++oppositeOutputs;
                    }
                    tick = timer.WaitForNextTickAsync(timeout.Token).AsTask();
                    continue;
                }
                var frame = await read;
                var id = frame.Header.OpenRequestId;
                if (!sessions.TryGetValue(id, out var identity) || frame.Header.SessionId != identity.SessionId)
                    throw new InvalidOperationException("Unexpected native association.");
                if (frame.Header.Kind == ShellFrameKind.InputText)
                {
                    var text = Encoding.Unicode.GetString(frame.Payload.Span);
                    if (id == 1)
                    {
                        if (heldInput || text != "held") throw new InvalidOperationException("Unbounded or unexpected held input.");
                        heldInput = true; // Deliberately no InputAccepted for this one frame.
                    }
                    else
                    {
                        if (id == 2) { if (text != "p") throw new InvalidOperationException("Unexpected progress input."); ++oppositeInputs; }
                        else { if (text != "idle-alive") throw new InvalidOperationException("Unexpected idle input."); idleAlive = true; }
                        await pipe.WriteAsync(identity with { Kind = ShellFrameKind.InputAccepted, TextOffset = frame.Header.TextOffset }, ReadOnlyMemory<byte>.Empty, timeout.Token);
                    }
                }
                else if (frame.Header.Kind == ShellFrameKind.OutputConsumed)
                {
                    if (id != 1 || frame.Header.TextOffset != outputOffset) throw new InvalidOperationException("Blocked output received usable credit.");
                    consumed = frame.Header.TextOffset;
                }
                else if (frame.Header.Kind == ShellFrameKind.CloseSession)
                {
                    if (id == 3 || !closedAt.TryAdd(id, clock.Elapsed.TotalSeconds)) throw new InvalidOperationException("Idle/duplicate close.");
                    if (clock.Elapsed.TotalSeconds < 29.5 || clock.Elapsed.TotalSeconds > 34) throw new InvalidOperationException("Native stall deadline outside observed bound.");
                }
                else throw new InvalidOperationException("Unexpected native stall frame.");
                read = pipe.ReadAsync(timeout.Token);
            }
            if (!heldInput || closedAt.Count != 2 || oppositeInputs < 20 || oppositeOutputs < 20 || clock.Elapsed.TotalSeconds < 32)
                throw new InvalidOperationException("Missing independent stall/progress/idle evidence.");
            while (!File.Exists(fixture + ".stall-result")) await Task.Delay(10, timeout.Token);
            await child.StopAsync(ShellCompanionStopReason.ContextRemoved, Task.CompletedTask);
            try { await read; } catch (IOException) { } catch (OperationCanceledException) { }
        }
        catch (Exception error) { failure = error.ToString(); }
        bool exited = childId != 0;
        if (childId != 0) { try { using var process = Process.GetProcessById(childId); exited = process.WaitForExit(3000); } catch (ArgumentException) { } }
        Console.WriteLine(JsonSerializer.Serialize(new { mode="native-stalls", childId, exited, elapsed=clock.Elapsed.TotalSeconds, closedAt, oppositeInputs, oppositeOutputs, idleAlive, failure }));
        return exited && failure is null ? 0 : 1;
    }
}
