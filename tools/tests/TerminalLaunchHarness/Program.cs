using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Reflection;
using TheConnectorApp.NativeShell.Companion;

if (Path.GetFileNameWithoutExtension(args[0]) == "native-stalls") return await NativeStallScenario.RunAsync(args[0]);
if (Path.GetFileNameWithoutExtension(args[0]) == "native-cancel-late") return await NativeCancelScenario.RunAsync(args[0]);
if (Path.GetFileNameWithoutExtension(args[0]) == "native-factory-race") return await NativeRaceScenario.RunAsync(args[0]);
if (Path.GetFileNameWithoutExtension(args[0]).StartsWith("native-cleanup-", StringComparison.Ordinal)) return await NativeCleanupScenario.RunAsync(args[0]);
if (Path.GetFileNameWithoutExtension(args[0]).StartsWith("host-", StringComparison.Ordinal))
    return await HostScenarios.RunAsync(args[0]);

int childId = 0;
bool authenticated = false;
int authorizedOpenRequests = 0;
string? failure = null;
using var extraEvent = new EventWaitHandle(false, EventResetMode.ManualReset);
bool checkExtraHandle = Path.GetFileNameWithoutExtension(args[0]) == "extra-handle";
if (checkExtraHandle)
{
    if (!FixtureHandles.SetHandleInformation(extraEvent.SafeWaitHandle, 1, 1)) throw new InvalidOperationException("Fixture event inheritance failed.");
    File.WriteAllText(args[0] + ".extra-handle", extraEvent.SafeWaitHandle.DangerousGetHandle().ToInt64().ToString());
}
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    await using (var child = await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", timeout.Token))
    {
        childId = child.ChildId;
        authenticated = child.Pipe.IsAuthenticated;
        if (Path.GetFileNameWithoutExtension(args[0]) == "factory-stopped-start")
            await child.Pipe.WriteAsync(new(ShellFrameKind.Availability,8,child.Pipe.LaunchId,Guid.Empty,1,0,0,0),
                new byte[]{1,0,0,0,0,0,0,0},timeout.Token);
        var request = await child.Pipe.ReadAsync(timeout.Token);
        if (request.Header.Kind == ShellFrameKind.OpenRequest) authorizedOpenRequests++;
        var mode = Path.GetFileNameWithoutExtension(args[0]);
        if (mode == "write-stall")
        {
            for (int i = 0; i < 10000; i++)
                await child.Pipe.WriteAsync(new(ShellFrameKind.PresentWindow, 0, child.Pipe.LaunchId, Guid.Empty, 0, 0, 0, 0), ReadOnlyMemory<byte>.Empty, timeout.Token);
            throw new InvalidOperationException("Fixture never blocked its pipe write.");
        }
        if (mode is "native-partial" or "native-wrong-direction")
        {
            // Malicious server wire injection is fixture-only. Production has no
            // unsafe-write API or flags; the actual client must reject this input.
            var raw = (NamedPipeServerStream)typeof(ShellPipe).GetField("stream", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(child.Pipe)!;
            if (mode == "native-partial") await raw.WriteAsync(new byte[] { 0x53 }, timeout.Token);
            else await ShellWire.WriteFrameAsync(raw, new(ShellFrameKind.OpenRequest, 8, child.Pipe.LaunchId, Guid.Empty, 0, 0, 1, 0),
                new byte[] { 80, 0, 0, 0, 24, 0, 0, 0 }, timeout.Token);
            await child.Pipe.Completion.WaitAsync(timeout.Token);
        }
        if (Path.GetFileNameWithoutExtension(args[0]) == "idle") await Task.Delay(6500, timeout.Token);
    }
}
catch (Exception e) { failure = e.GetType().Name; }
var observed = new List<int>();
if (File.Exists(args[0] + ".pids"))
    observed.AddRange(File.ReadAllLines(args[0] + ".pids").Where(line => int.TryParse(line, out _)).Select(int.Parse));
if (childId != 0 && !observed.Contains(childId)) observed.Add(childId);
bool exited = observed.Count != 0;
foreach (int id in observed)
{
    try { using var child = Process.GetProcessById(id); exited &= child.WaitForExit(3000); }
    catch (ArgumentException) { }
}
bool extraHandleLeaked = checkExtraHandle && extraEvent.WaitOne(0);
Console.WriteLine(JsonSerializer.Serialize(new { authenticated, childId, exited, observed, authorizedOpenRequests, extraHandleLeaked, failure }));
return authenticated && exited ? 0 : 1;

internal static class FixtureHandles
{
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool SetHandleInformation(SafeWaitHandle handle, uint mask, uint flags);
}
