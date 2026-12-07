using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TheConnectorApp.NativeShell.Companion;

internal static class NativeCleanupScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        var mode = Path.GetFileNameWithoutExtension(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var timer = Stopwatch.StartNew();
        int childId = 0, opens = 0, exitCode = -1;
        string? failure = null;
        try
        {
            await using var child = await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", deadline.Token);
            childId = child.ChildId;
            using var process = Process.GetProcessById(childId);
            var pipe = child.Pipe;
            // Return case exercises the existing five-second availability timeout.
            if (mode != "native-cleanup-return")
                await pipe.WriteAsync(new(ShellFrameKind.Availability,8,pipe.LaunchId,Guid.Empty,1,0,0,0),new byte[]{1,0,0,0,0,0,0,0},deadline.Token);
            if (mode.StartsWith("native-cleanup-close-",StringComparison.Ordinal))
            {
                ShellFrameHeader first = default;
                for (int i=0;i<2;++i)
                {
                    var frame = await pipe.ReadAsync(deadline.Token);
                    if(frame.Header.Kind != ShellFrameKind.OpenRequest) throw new InvalidOperationException("Missing cleanup session.");
                    ++opens;
                    var identity = frame.Header with {SessionId=Guid.NewGuid(),PayloadLength=0};
                    if(i==0) first=identity;
                    await pipe.WriteAsync(identity with {Kind=ShellFrameKind.OpenResult,PayloadLength=4},new byte[4],deadline.Token);
                    await pipe.WriteAsync(identity with {Kind=ShellFrameKind.SessionReady},ReadOnlyMemory<byte>.Empty,deadline.Token);
                }
                await pipe.WriteAsync(first with {Kind=ShellFrameKind.OutputText,PayloadLength=8192,TextOffset=4096},Encoding.Unicode.GetBytes(new string('x',4096)),deadline.Token);
                while(!File.Exists(fixture+".blocked")) await Task.Delay(5,deadline.Token);
                File.WriteAllText(fixture+".canclose","callback-blocked");
                if(mode.EndsWith("-throw",StringComparison.Ordinal))
                {
                    var close = await pipe.ReadAsync(deadline.Token);
                    if(close.Header.Kind != ShellFrameKind.CloseSession || close.Header.SessionId != first.SessionId)
                        throw new InvalidOperationException("Closer did not reach actual session close while callback blocked.");
                    if(File.Exists(fixture+".closed")) throw new InvalidOperationException("Closer returned before callback release.");
                    File.WriteAllText(fixture+".failure","throw-with-closer-pending");
                }
            }
            await process.WaitForExitAsync(deadline.Token);
            exitCode=process.ExitCode; // Before await-using Stop/job cleanup can mask the native result.
            var scope=File.ReadAllText(fixture+".scope-drained");
            if(exitCode!=0 || File.ReadAllText(fixture+".cleanup-result")!="expected-exit-stopped" ||
                scope != (mode.StartsWith("native-cleanup-close-",StringComparison.Ordinal) ? "released-callback-routing-closer-drained" : "routing-drained"))
                throw new InvalidOperationException("Scenario failed to release/join before scope exit.");
        }
        catch(Exception error) { failure=error.ToString(); }
        Console.WriteLine(JsonSerializer.Serialize(new {mode,childId,opens,exitCode,elapsedSeconds=timer.Elapsed.TotalSeconds,failure}));
        return failure is null && exitCode==0 ? 0 : 1;
    }
}
