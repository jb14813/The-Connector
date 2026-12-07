using System.Diagnostics;
using System.Text.Json;
using TheConnectorApp.NativeShell.Companion;

internal static class NativeRaceScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int childId = 0, opens = 0;
        string? failure = null;
        try
        {
            await using var child = await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", deadline.Token);
            childId = child.ChildId;
            var pipe = child.Pipe;
            await pipe.WriteAsync(new(ShellFrameKind.Availability,8,pipe.LaunchId,Guid.Empty,1,0,0,0),new byte[]{1,0,0,0,0,0,0,0},deadline.Token);
            try
            {
                while (true)
                {
                    var frame = await pipe.ReadAsync(deadline.Token);
                    if (frame.Header.Kind == ShellFrameKind.OpenRequest)
                    {
                        if (++opens > 3) throw new InvalidOperationException("Race created extra native opens.");
                        var identity = frame.Header with {SessionId=Guid.NewGuid(),PayloadLength=0};
                        await pipe.WriteAsync(identity with {Kind=ShellFrameKind.OpenResult,PayloadLength=4},new byte[4],deadline.Token);
                        await pipe.WriteAsync(identity with {Kind=ShellFrameKind.SessionReady},ReadOnlyMemory<byte>.Empty,deadline.Token);
                    }
                    else if (frame.Header.Kind is not (ShellFrameKind.CloseSession or ShellFrameKind.CancelOpen))
                        throw new InvalidOperationException("Concurrent stop allowed input/other work.");
                }
            }
            catch (IOException) { } // actual native Stop closes its one authenticated pipe
            while (!File.Exists(fixture+".race-result")) await Task.Delay(10,deadline.Token);
            if (File.ReadAllText(fixture+".race-result") != "0") throw new InvalidOperationException("Native factory/Start/RequestOpen race assertion failed.");
        }
        catch(Exception error) {failure=error.ToString();}
        bool exited=childId!=0;
        if(childId!=0) {try{using var child=Process.GetProcessById(childId);exited=child.WaitForExit(3000);}catch(ArgumentException){} }
        Console.WriteLine(JsonSerializer.Serialize(new {mode="native-factory-race",childId,exited,preStopOpens=opens,failure}));
        return exited && failure is null ? 0 : 1;
    }
}
