using System.Diagnostics;
using System.Text.Json;
using TheConnectorApp;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;
using TheConnectorApp.Tests.NativeShell;

internal static class HostIdentityScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var openGate = new ManualResetEventSlim();
        var source = new ControlledShellSource { OpenGate = openGate };
        await using var owner = new ShellSessionOwner(source);
        await using var host = new ShellCompanionHost(new ConnectionContext(), owner, new TerminalCompanionLauncher());
        string? failure = null;
        int childId = 0;
        bool reservedBeforeReady = false, endedRetired = false, exited = false;
        async Task Until(Func<bool> predicate)
        {
            while (!predicate())
            {
                if (File.Exists(fixture + ".error")) throw new InvalidOperationException(File.ReadAllText(fixture + ".error"));
                await Task.Delay(10, deadline.Token);
            }
        }
        try
        {
            await host.PresentAsync(deadline.Token);
            await source.OpenEntered.Task.WaitAsync(deadline.Token);
            await Until(() => File.Exists(fixture + ".identity-reserved"));
            childId = int.Parse(File.ReadAllText(fixture + ".ready"));
            reservedBeforeReady = source.OpenCalls == 1 && owner.ReservedCount == 1 && source.Channels.Count == 0;
            if (!reservedBeforeReady) throw new InvalidOperationException("Missing actual blocked-constructor owner reservation.");
            await Until(() => File.Exists(fixture + ".identity-live"));
            if (source.OpenCalls != 1) throw new InvalidOperationException("Identity query created an extra channel.");
            openGate.Set();
            await Until(() => File.Exists(fixture + ".identity-ready"));
            if (source.OpenCalls != 1 || source.Channels.Count != 1 || source.Channels[0].DisposeCount != 0)
                throw new InvalidOperationException("Identity query mutated live channel ownership.");
            source.Channels[0].Finish(Path.GetFileNameWithoutExtension(fixture).EndsWith("read-error", StringComparison.Ordinal));
            await Until(() => File.Exists(fixture + ".identity-retired"));
            endedRetired = source.OpenCalls == 4 && source.Channels.Count == 4 && source.Channels[0].DisposeCount == 1 && owner.ReservedCount == 3;
            if (!endedRetired) throw new InvalidOperationException("Old ended record did not retire before three explicit sentinel opens.");
            source.Available = false;
            source.ReplaceTransport();
            await Until(() => File.Exists(fixture + ".identity-unavailable"));
            await Until(() => owner.ReservedCount == 0);
            if (source.OpenCalls != 4 || source.Channels.Any(c => c.DisposeCount != 1 || c.WrittenText.Length != 0))
                throw new InvalidOperationException("Ended/refused identity queries opened, wrote, or double-disposed a channel.");
            File.WriteAllText(fixture + ".identity-stop", "stop-query");
            await Until(() => File.Exists(fixture + ".done"));
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            openGate.Set();
            host.Revoke(ShellCompanionStopReason.ContextRemoved);
            await host.DisposeAsync();
            if (childId == 0 && File.Exists(fixture + ".ready")) childId = int.Parse(File.ReadAllText(fixture + ".ready"));
            if (childId != 0)
            {
                try { using var child = Process.GetProcessById(childId); exited = child.HasExited; }
                catch (ArgumentException) { exited = true; }
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { mode = Path.GetFileNameWithoutExtension(fixture), childId, exited,
            reservedBeforeReady, endedRetired, source.OpenCalls, disposed = source.Channels.Select(c => c.DisposeCount).ToArray(), failure }));
        return failure is null && exited ? 0 : 1;
    }
}
