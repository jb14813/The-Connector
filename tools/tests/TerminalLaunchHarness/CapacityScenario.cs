using System.Diagnostics;
using System.Text.Json;
using TheConnectorApp.NativeShell.Companion;

internal static class CapacityScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int childId=0, unexpectedFrames=0;
        bool exited=false, prestart=false, raced=false, stale=false;
        string? failure=null;
        try
        {
            await using var child=await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", deadline.Token);
            childId=child.ChildId;
            var pipe=child.Pipe;
            var receive=Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await pipe.ReadAsync(deadline.Token);
                        Interlocked.Increment(ref unexpectedFrames);
                    }
                }
                catch (Exception) when (pipe.Completion.IsCompleted || deadline.IsCancellationRequested) { }
            });
            async Task Until(string suffix)
            {
                while (!File.Exists(fixture+suffix))
                {
                    if (File.Exists(fixture+".error")) throw new InvalidOperationException(File.ReadAllText(fixture+".error"));
                    if (receive.IsFaulted) await receive;
                    if (pipe.Completion.IsCompleted) throw new IOException("Capacity peer stopped before "+suffix);
                    await Task.Delay(5,deadline.Token);
                }
            }
            async Task Snapshot(bool available, int count, long generation, long revision)
            {
                var payload=new byte[8];
                BitConverter.GetBytes(available?1:0).CopyTo(payload,0);
                BitConverter.GetBytes(count).CopyTo(payload,4);
                await pipe.WriteAsync(new(ShellFrameKind.Availability,8,pipe.LaunchId,Guid.Empty,generation,revision,0,0),payload,deadline.Token);
            }
            try
            {
                await Until(".capacity-routing");
                await Snapshot(true,Path.GetFileNameWithoutExtension(fixture)=="host-adapter-capacity-snapshot"?2:0,8,4);
                await Until(".capacity-held"); prestart=true;
                await Until(".capacity-raced"); raced=true;
                await Snapshot(true,0,9,5);
                await Until(".capacity-stale"); stale=true;
                await Snapshot(false,0,0,6);
                await Until(".done");
                await pipe.Completion.WaitAsync(deadline.Token);
            }
            finally
            {
                await child.StopAsync(null,Task.CompletedTask);
                try { await receive.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
        }
        catch (Exception error) { failure=error.ToString(); }
        if (childId!=0)
        {
            try { using var child=Process.GetProcessById(childId); exited=child.WaitForExit(3000); }
            catch (ArgumentException) { exited=true; }
        }
        if (File.Exists(fixture+".error")) failure=File.ReadAllText(fixture+".error");
        if (unexpectedFrames!=0) failure="Pre-Start admission unexpectedly emitted "+unexpectedFrames+" frames; "+failure;
        Console.WriteLine(JsonSerializer.Serialize(new { mode=Path.GetFileNameWithoutExtension(fixture),childId,exited,prestart,raced,stale,unexpectedFrames,failure }));
        return failure is null && exited && prestart && raced && stale ? 0 : 1;
    }
}
