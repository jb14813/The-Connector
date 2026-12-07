using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TheConnectorApp.NativeShell.Companion;

internal static class IdentityBoundaryScenario
{
    internal static async Task<int> RunAsync(string fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int childId = 0, opens = 0, closes = 0;
        bool unreserved = false, noticePending = false, exited = false;
        string? failure = null;
        async Task Until(string suffix)
        {
            while (!File.Exists(fixture + suffix))
            {
                if (File.Exists(fixture + ".error")) throw new InvalidOperationException(File.ReadAllText(fixture + ".error"));
                await Task.Delay(5, deadline.Token);
            }
        }
        try
        {
            await using var child = await new TerminalCompanionLauncher().StartAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", "127.0.0.1", deadline.Token);
            childId = child.ChildId;
            var pipe = child.Pipe;
            async Task<ShellFrameHeader> Open(int number)
            {
                var frame = await pipe.ReadAsync(deadline.Token);
                if (frame.Header.Kind != ShellFrameKind.OpenRequest || frame.Header.OpenRequestId != (ulong)number ||
                    frame.Header.Generation != 8 || frame.Header.InvalidationRevision != 4 || frame.Header.SessionId != Guid.Empty)
                    throw new InvalidOperationException("Unexpected identity-boundary request or extra side effect.");
                ++opens;
                return frame.Header with { SessionId = Guid.Parse($"00000000-0000-0000-0000-{number:D12}"), PayloadLength = 0 };
            }
            async Task Reserve(ShellFrameHeader identity, bool ready)
            {
                await pipe.WriteAsync(identity with { Kind = ShellFrameKind.OpenResult, PayloadLength = 4 }, new byte[4], deadline.Token);
                if (ready) await pipe.WriteAsync(identity with { Kind = ShellFrameKind.SessionReady }, ReadOnlyMemory<byte>.Empty, deadline.Token);
            }
            async Task Close(ShellFrameHeader identity)
            {
                var frame = await pipe.ReadAsync(deadline.Token);
                if (frame.Header.Kind != ShellFrameKind.CloseSession || frame.Header.SessionId != identity.SessionId ||
                    frame.Header.OpenRequestId != identity.OpenRequestId || frame.Header.Generation != 8 || frame.Header.InvalidationRevision != 4)
                    throw new InvalidOperationException("Explicit adapter Close did not own exactly its association.");
                ++closes;
                await pipe.WriteAsync(identity with { Kind = ShellFrameKind.SessionEnded, PayloadLength = 8 }, new byte[] { 6, 0, 1, 0, 0, 0, 0, 0 }, deadline.Token);
            }
            await Until(".identity-routing"); // Native has queried truly unknown availability.
            await pipe.WriteAsync(new(ShellFrameKind.Availability, 8, pipe.LaunchId, Guid.Empty, 8, 4, 0, 0), new byte[] { 1, 0, 0, 0, 0, 0, 0, 0 }, deadline.Token);
            var refused = await Open(1);
            File.WriteAllText(fixture + ".identity-issued", "server-observed-request-before-result");
            await Until(".identity-unreserved"); unreserved = true;
            await pipe.WriteAsync(refused with { Kind = ShellFrameKind.OpenResult, PayloadLength = 4, SessionId = Guid.Empty }, new byte[] { 1, 0, 0, 0 }, deadline.Token);
            var reserved = await Open(2);
            await Reserve(reserved, false);
            await Close(reserved);
            await Until(".identity-reserved-closed");
            File.WriteAllText(fixture + ".identity-close-acked", "closed-own-reserved-session");
            var pending = await Open(3);
            await Reserve(pending, true);
            await Until(".identity-output-ready");
            await pipe.WriteAsync(pending with { Kind = ShellFrameKind.OutputText, PayloadLength = 2, TextOffset = 1 }, Encoding.Unicode.GetBytes("x"), deadline.Token);
            await Until(".identity-output-entered");
            await pipe.WriteAsync(pending with { Kind = ShellFrameKind.SessionEnded, PayloadLength = 8 }, new byte[] { 7, 0, 1, 0, 0, 0, 0, 0 }, deadline.Token);
            await pipe.WriteAsync(new(ShellFrameKind.PresentWindow, 0, pipe.LaunchId, Guid.Empty, 0, 0, 0, 0), ReadOnlyMemory<byte>.Empty, deadline.Token);
            await Until(".identity-notice-pending"); noticePending = true;
            var live = await Open(4); // An unexpected output receipt fails this strict read.
            await Reserve(live, true);
            await Close(live);
            await Until(".identity-connected-closed");
            File.WriteAllText(fixture + ".identity-connected-acked", "closed-own-connected-session");
            var stopped = await Open(5);
            await Reserve(stopped, true);
            await Until(".done");
            // Child exit may already have disposed/revoked authentication; do
            // not start a new read after native Stop. Observe owned completion.
            await pipe.Completion.WaitAsync(deadline.Token);
        }
        catch (Exception error) { failure = error.ToString(); }
        if (childId != 0)
        {
            try { using var child = Process.GetProcessById(childId); exited = child.WaitForExit(3000); }
            catch (ArgumentException) { exited = true; }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { mode = "host-adapter-identity-boundaries", childId, exited, opens, closes, unreserved, noticePending, failure }));
        return failure is null && exited ? 0 : 1;
    }
}
