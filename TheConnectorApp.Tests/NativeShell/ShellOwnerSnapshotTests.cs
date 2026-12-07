using System;
using System.Text;
using System.Threading.Tasks;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public class ShellOwnerSnapshotTests
{
    // A check outside the reservation gate permits a stale UI gesture to open a replacement PTY.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldSnapshotCannotOpenOnReplacementTransport(bool notify)
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var old = owner.GetSnapshot();
        source.ReplaceTransport(notify);
        owner.NotifyTransportAvailable();
        Assert.False(owner.TryOpen(80, 24, old.Generation, old.InvalidationRevision, out _));
        Assert.Equal(0, source.OpenCalls);
        Assert.Equal(0, owner.ReservedCount);
        var current = owner.GetSnapshot();
        Assert.True(owner.TryOpen(80, 24, current.Generation, current.InvalidationRevision, out var session));
        Assert.True(await session!.Ready.WaitAsync(ShellSessionTests.Deadline));
        Assert.Equal(current.Generation, session.TransportGeneration);
    }

    [Fact]
    public async Task RevisionRejectsOldGestureEvenWithoutGenerationChange()
    {
        await using var owner = new ShellSessionOwner(new ControlledShellSource());
        var old = owner.GetSnapshot();
        owner.Invalidate();
        owner.NotifyTransportAvailable();
        var current = owner.GetSnapshot();
        Assert.Equal(old.Generation, current.Generation);
        Assert.False(owner.TryOpen(80, 24, old.Generation, old.InvalidationRevision, out _));
        Assert.Equal(0, owner.ReservedCount);
    }

    [Fact]
    public async Task SnapshotTracksUnavailableAndPhysicalReservations()
    {
        using var gate = new System.Threading.ManualResetEventSlim();
        var source = new ControlledShellSource { CloseGate = gate };
        await using var owner = new ShellSessionOwner(source);
        var session = await ShellSessionTests.Open(owner);
        try
        {
            session.Close();
            await source.Channels[0].CloseEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            Assert.Equal(1, owner.GetSnapshot().ReservedCount);
            owner.Invalidate();
            Assert.False(owner.GetSnapshot().Available);
        }
        finally { gate.Set(); }
        await session.Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(0, owner.GetSnapshot().ReservedCount);
    }

    // First cause survives, but later revocation must still discard retained final output.
    [Fact]
    public async Task EofThenInvalidationUpgradesDiscardWithoutLosingTextNotification()
    {
        using var gate = new System.Threading.ManualResetEventSlim();
        var source = new ControlledShellSource { CloseGate = gate };
        await using var owner = new ShellSessionOwner(source);
        var session = await ShellSessionTests.Open(owner);
        try
        {
            source.Channels[0].Feed(Encoding.UTF8.GetBytes("final"));
            source.Channels[0].Finish(false);
            await session.Ended.WaitAsync(ShellSessionTests.Deadline);
            Assert.Equal(new ShellSessionEnd(ShellEndReason.Eof, false), session.EndInfo);
            Assert.NotEmpty(await session.Ended);
            source.ReplaceTransport();
            Assert.Equal(new ShellSessionEnd(ShellEndReason.Eof, true), session.EndInfo);
            Assert.Empty(session.DrainOutput());
        }
        finally { gate.Set(); }
        await session.Completion.WaitAsync(ShellSessionTests.Deadline);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task ChannelTerminationHasStructuredCause(bool error, int expected)
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await ShellSessionTests.Open(owner);
        source.Channels[0].Finish(error);
        await session.Completion.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal((ShellEndReason)expected, session.EndInfo!.Value.Reason);
        Assert.DoesNotContain("secret", await session.Ended);
    }
}
