using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;
using TheConnectorApp.Tests.NativeShell;

// Deterministic actual owner/endpoint boundary, not the broker's timer loop.
internal static class CapacityRefusalScenario
{
    // Scripted authenticated wire below actual adapter admission, not broker timing.
    internal static async Task<int> RunLateAsync(string fixture)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int childId=0, unexpected=0, cancels=0;
        bool exited=false, localEnd=false, lateObserved=false;
        string? failure=null;
        try
        {
            await using var child=await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(),Guid.NewGuid(),"fixture","127.0.0.1",deadline.Token);
            childId=child.ChildId;
            var pipe=child.Pipe;
            async Task Until(string suffix)
            {
                while(!File.Exists(fixture+suffix))
                {
                    if(File.Exists(fixture+".error")) throw new InvalidOperationException(File.ReadAllText(fixture+".error"));
                    if(pipe.Completion.IsCompleted) throw new IOException("Native ended before "+suffix);
                    await Task.Delay(5,deadline.Token);
                }
            }
            async Task Snapshot(bool available,long revision)
            {
                var payload=new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(payload,available?1u:0u);
                await pipe.WriteAsync(new(ShellFrameKind.Availability,8,pipe.LaunchId,Guid.Empty,available?8:0,revision,0,0),payload,deadline.Token);
            }
            Task? receive=null;
            try
            {
                await Until(".capacity-routing");
                await Snapshot(true,4);
                var identities=new List<ShellFrameHeader>();
                for(int i=0;i<2;++i)
                {
                    var frame=await pipe.ReadAsync(deadline.Token);
                    if(frame.Header.Kind!=ShellFrameKind.OpenRequest || frame.Header.OpenRequestId!=(ulong)i+1 ||
                        frame.Header.Generation!=8 || frame.Header.InvalidationRevision!=4)
                        throw new InvalidOperationException("Missing genuine issued old association");
                    identities.Add(frame.Header);
                }
                receive=Task.Run(async () =>
                {
                    try
                    {
                        while(true)
                        {
                            var frame=await pipe.ReadAsync(deadline.Token);
                            if(frame.Header.Kind==ShellFrameKind.CancelOpen && identities.Any(h=>
                                h.OpenRequestId==frame.Header.OpenRequestId && h.Generation==frame.Header.Generation &&
                                h.InvalidationRevision==frame.Header.InvalidationRevision)) Interlocked.Increment(ref cancels);
                            else Interlocked.Increment(ref unexpected);
                        }
                    }
                    catch(Exception) when(pipe.Completion.IsCompleted || deadline.IsCancellationRequested) { }
                });
                await Snapshot(false,5);
                await Until(".capacity-local-end-consumed"); localEnd=true;
                Console.WriteLine("Actual issued requests locally ended; native Closed/noSession/refusal=false observed before old-association OpenResult=2.");
                foreach(var identity in identities)
                    await pipe.WriteAsync(identity with { Kind=ShellFrameKind.OpenResult,PayloadLength=4 },new byte[]{2,0,0,0},deadline.Token);
                // Ordered after both results: actual receiver/availability barrier.
                await Snapshot(false,6);
                await Until(".capacity-late-observed"); lateObserved=true;
                await Until(".done");
                await pipe.Completion.WaitAsync(deadline.Token);
            }
            finally
            {
                await child.StopAsync(null,Task.CompletedTask);
                if(receive is not null) await receive.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch(Exception error) { failure=error.ToString(); }
        if(childId!=0)
        {
            try { using var process=Process.GetProcessById(childId); exited=process.WaitForExit(3000); }
            catch(ArgumentException) { exited=true; }
        }
        if(File.Exists(fixture+".error")) failure=File.ReadAllText(fixture+".error");
        if(unexpected!=0) failure="Late retained input or unexpected frame: "+unexpected+"; "+failure;
        Console.WriteLine(JsonSerializer.Serialize(new {mode="host-adapter-capacity-late-refusal",childId,exited,localEnd,lateObserved,cancels,unexpected,failure}));
        return failure is null && exited && localEnd && lateObserved?0:1;
    }

    internal static async Task<int> RunAsync(string fixture)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var closeGate=new ManualResetEventSlim();
        var source=new ControlledShellSource { CloseGate=closeGate };
        await using var owner=new ShellSessionOwner(source);
        var sessions=new List<ShellSession>();
        int childId=0, requests=0, refused=0;
        bool exited=false, physicalHeld=false, refusalObserved=false;
        string? failure=null;
        try
        {
            await using var child=await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(),Guid.NewGuid(),"fixture","127.0.0.1",deadline.Token);
            childId=child.ChildId;
            var pipe=child.Pipe;
            async Task Until(string suffix)
            {
                while(!File.Exists(fixture+suffix))
                {
                    if(File.Exists(fixture+".error")) throw new InvalidOperationException(File.ReadAllText(fixture+".error"));
                    if(pipe.Completion.IsCompleted) throw new IOException("Native ended before "+suffix);
                    await Task.Delay(5,deadline.Token);
                }
            }
            async Task Snapshot()
            {
                var s=owner.GetSnapshot();
                var payload=new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(payload,s.Available?1u:0u);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4),(uint)s.ReservedCount);
                await pipe.WriteAsync(new(ShellFrameKind.Availability,8,pipe.LaunchId,Guid.Empty,s.Generation,s.InvalidationRevision,0,0),payload,deadline.Token);
            }
            async Task<(ShellFrameHeader Identity,ShellSession? Session)> Open()
            {
                var frame=await pipe.ReadAsync(deadline.Token);
                if(frame.Header.Kind!=ShellFrameKind.OpenRequest ||
                    frame.Header.OpenRequestId!=(ulong)++requests ||
                    BinaryPrimitives.ReadUInt32LittleEndian(frame.Payload.Span)!=80 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(frame.Payload.Span[4..])!=24)
                    throw new InvalidOperationException("Unexpected capacity OpenRequest or side effect");
                var admitted=owner.TryOpen(80,24,frame.Header.Generation,frame.Header.InvalidationRevision,out var session);
                if(admitted != (session is not null)) throw new InvalidOperationException("Owner result mismatch");
                if(session is not null) sessions.Add(session); else ++refused;
                var identity=frame.Header with { SessionId=session?.Id??Guid.Empty,PayloadLength=0 };
                await pipe.WriteAsync(identity with { Kind=ShellFrameKind.OpenResult,PayloadLength=4 },
                    admitted?new byte[4]:new byte[]{2,0,0,0},deadline.Token);
                if(session is not null && await session.Ready.WaitAsync(deadline.Token))
                    await pipe.WriteAsync(identity with { Kind=ShellFrameKind.SessionReady },ReadOnlyMemory<byte>.Empty,deadline.Token);
                return (identity,session);
            }
            async Task End(ShellFrameHeader identity,ShellSession session)
            {
                await session.Ended.WaitAsync(deadline.Token);
                var end=session.EndInfo??throw new InvalidOperationException("Missing real end result");
                var payload=new byte[8];
                BinaryPrimitives.WriteUInt16LittleEndian(payload,(ushort)end.Reason);
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2),end.DiscardOutput?(ushort)1:(ushort)0);
                await pipe.WriteAsync(identity with { Kind=ShellFrameKind.SessionEnded,PayloadLength=8 },payload,deadline.Token);
            }
            try
            {
                await Until(".capacity-routing"); await Snapshot();
                var a=await Open(); var b=await Open();
                await Snapshot();
                var close=await pipe.ReadAsync(deadline.Token);
                if(close.Header.Kind!=ShellFrameKind.CloseSession || close.Header.SessionId!=a.Session!.Id)
                    throw new InvalidOperationException("A did not close only its own association");
                a.Session.Close();
                await source.Channels[0].CloseEntered.Task.WaitAsync(deadline.Token);
                if(a.Session.Completion.IsCompleted || owner.ReservedCount!=2) throw new InvalidOperationException("Physical A released early");
                physicalHeld=true;
                await End(a.Identity,a.Session);
                File.WriteAllText(fixture+".capacity-physical-held","actual-channel-disposal-blocked");
                // No new snapshot until C and D exercise the real unmatched
                // physical reservation. The announced raw count remains two.
                var c=await Open(); var d=await Open();
                if(c.Session is null || d.Session is not null || source.OpenCalls!=3 ||
                    owner.ReservedCount!=3 || a.Session.Completion.IsCompleted)
                    throw new InvalidOperationException("Physical three-slot refusal prerequisite missing");
                await Until(".capacity-definitive-refusal");
                Console.WriteLine("Observed real owner OpenResult=2, native Failed/noSession; A disposal still blocked.");
                await Until(".capacity-refusal-observed"); refusalObserved=true;
                closeGate.Set(); await a.Session.Completion.WaitAsync(deadline.Token);
                File.WriteAllText(fixture+".capacity-physical-released","actual-completion");
                source.Channels[2].Finish(error:true);
                await End(c.Identity,c.Session);
                await c.Session.Completion.WaitAsync(deadline.Token);
                await Until(".capacity-read-retained");
                source.FailOpen=true;
                await Snapshot();
                var e=await Open();
                if(e.Session is null || await e.Session.Ready) throw new InvalidOperationException("Reserved open-failure prerequisite missing");
                await End(e.Identity,e.Session);
                await e.Session.Completion.WaitAsync(deadline.Token);
                await Until(".done");
                await pipe.Completion.WaitAsync(deadline.Token);
            }
            finally
            {
                closeGate.Set();
                foreach(var session in sessions) session.Close();
                await Task.WhenAll(sessions.Select(s=>s.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
                await child.StopAsync(null,Task.CompletedTask);
            }
        }
        catch(Exception error) { failure=error.ToString(); }
        finally
        {
            closeGate.Set();
            foreach(var session in sessions) session.Close();
            await Task.WhenAll(sessions.Select(s=>s.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        if(childId!=0)
        {
            try { using var child=Process.GetProcessById(childId); exited=child.WaitForExit(3000); }
            catch(ArgumentException) { exited=true; }
        }
        if(File.Exists(fixture+".error")) failure=File.ReadAllText(fixture+".error");
        if(failure is null && (source.OpenCalls!=4 || refused!=1 || owner.ReservedCount!=0 ||
            source.Channels.Count!=3 || source.Channels.Any(c=>c.DisposeCount!=1)))
            failure="Unexpected real reservation/physical cleanup count";
        Console.WriteLine(JsonSerializer.Serialize(new {mode="host-adapter-capacity-refusal",childId,exited,requests,refused,
            source.OpenCalls,physicalHeld,refusalObserved,disposed=source.Channels.Select(c=>c.DisposeCount).ToArray(),failure}));
        return failure is null && exited && physicalHeld && refusalObserved?0:1;
    }
}
