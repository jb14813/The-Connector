using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TheConnectorApp.NativeShell.Companion;

internal static class NativeCancelScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int childId = 0, opens = 0;
        bool canceled = false, lateClosed = false, fresh = false;
        string? failure = null;
        try
        {
            await using var child = await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", timeout.Token);
            childId = child.ChildId;
            var pipe = child.Pipe;
            await pipe.WriteAsync(new(ShellFrameKind.Availability, 8, pipe.LaunchId, Guid.Empty, 1, 0, 0, 0), new byte[]{1,0,0,0,0,0,0,0}, timeout.Token);
            var first = await pipe.ReadAsync(timeout.Token);
            if (first.Header.Kind != ShellFrameKind.OpenRequest || first.Header.OpenRequestId != 1) throw new InvalidOperationException("Missing pending open.");
            ++opens;
            File.WriteAllText(fixture+".cancel", "issued-before-cancel");
            var cancel = await pipe.ReadAsync(timeout.Token);
            if (cancel.Header.Kind != ShellFrameKind.CancelOpen || cancel.Header.OpenRequestId != 1 || cancel.Header.SessionId != Guid.Empty)
                throw new InvalidOperationException("Pending request did not cancel without association.");
            canceled = true;
            var identity = first.Header with {SessionId=Guid.NewGuid(), PayloadLength=0};
            await pipe.WriteAsync(identity with {Kind=ShellFrameKind.OpenResult, PayloadLength=4}, new byte[4], timeout.Token);
            await pipe.WriteAsync(identity with {Kind=ShellFrameKind.SessionReady}, ReadOnlyMemory<byte>.Empty, timeout.Token);
            await pipe.WriteAsync(identity with {Kind=ShellFrameKind.OutputText, PayloadLength=8, TextOffset=4}, Encoding.Unicode.GetBytes("late"), timeout.Token);
            await pipe.WriteAsync(new(ShellFrameKind.PresentWindow,0,pipe.LaunchId,Guid.Empty,0,0,0,0),ReadOnlyMemory<byte>.Empty,timeout.Token);
            ShellFrameHeader? second = null;
            while (!fresh || !lateClosed)
            {
                var frame = await pipe.ReadAsync(timeout.Token);
                if (frame.Header.Kind == ShellFrameKind.CloseSession && frame.Header.OpenRequestId == 1 && frame.Header.SessionId == identity.SessionId)
                {
                    if (lateClosed) throw new InvalidOperationException("Duplicate close for late association.");
                    lateClosed = true;
                    await pipe.WriteAsync(identity with {Kind=ShellFrameKind.SessionEnded,PayloadLength=8},new byte[]{6,0,1,0,0,0,0,0},timeout.Token);
                }
                else if (frame.Header.Kind == ShellFrameKind.OpenRequest && frame.Header.OpenRequestId == 2)
                {
                    if (++opens != 2) throw new InvalidOperationException("Duplicate fresh request.");
                    second = frame.Header with {SessionId=Guid.NewGuid(),PayloadLength=0};
                    await pipe.WriteAsync(second.Value with {Kind=ShellFrameKind.OpenResult,PayloadLength=4},new byte[4],timeout.Token);
                    await pipe.WriteAsync(second.Value with {Kind=ShellFrameKind.SessionReady},ReadOnlyMemory<byte>.Empty,timeout.Token);
                }
                else if (frame.Header.Kind == ShellFrameKind.InputText && second is {} active && frame.Header.SessionId == active.SessionId && Encoding.Unicode.GetString(frame.Payload.Span) == "fresh") fresh = true;
                else throw new InvalidOperationException("Canceled association delivered input/credit or unexpected work.");
            }
            while (!File.Exists(fixture+".cancel-result")) await Task.Delay(10,timeout.Token);
            await child.StopAsync(ShellCompanionStopReason.ContextRemoved,Task.CompletedTask);
        }
        catch(Exception error) { failure=error.ToString(); }
        bool exited=childId!=0;
        if(childId!=0) {try{using var child=Process.GetProcessById(childId);exited=child.WaitForExit(3000);}catch(ArgumentException){} }
        Console.WriteLine(JsonSerializer.Serialize(new {mode="native-cancel-late",childId,exited,opens,canceled,lateClosed,fresh,failure}));
        return exited && failure is null ? 0 : 1;
    }
}
