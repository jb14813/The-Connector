using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using TheConnectorApp.NativeShell;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public class ShellCreditWindowTests
{
    // Unit-only bounds allow arbitrarily many tiny frames in the pipe/native queues.
    [Fact]
    public void TinyFramesAlsoConsumeFrameCredit()
    {
        var credit = new ShellCreditWindow(32768, 8);
        for (var i = 0; i < 8; i++)
        {
            Assert.True(credit.TryReserve(1, out var reservation));
            Assert.Equal((ulong)(i + 1), credit.Commit(reservation, 1));
        }
        Assert.False(credit.TryReserve(1, out _));
        credit.Acknowledge(1);
        credit.Acknowledge(1);
        Assert.True(credit.TryReserve(1, out var next));
        credit.Commit(next, 1);
        Assert.False(credit.TryReserve(1, out _));
        Assert.Throws<InvalidDataException>(() => credit.Acknowledge(100));
    }

    [Fact]
    public void ShortDrainCommitsActualUnitsAndEmptyOrRevokedDrainRefunds()
    {
        var credit = new ShellCreditWindow(4096, 1);
        Assert.True(credit.TryReserve(4096, out var shortDrain));
        Assert.Equal(1UL, credit.Commit(shortDrain, 1));
        credit.Acknowledge(1);
        Assert.True(credit.TryReserve(4096, out var empty));
        credit.Cancel(empty);
        Assert.True(credit.TryReserve(4096, out var revoked));
        credit.Cancel(revoked);
        Assert.True(credit.TryReserve(4096, out var next));
        Assert.Equal(2UL, credit.Commit(next, 1));
    }

    [Fact]
    public void OneProvisionalReservationAndTokensCannotBeReusedOrCrossLedgers()
    {
        var credit = new ShellCreditWindow(32768, 8);
        var other = new ShellCreditWindow(32768, 8);
        Assert.True(credit.TryReserve(4096, out var token));
        Assert.False(credit.TryReserve(1, out _));
        Assert.True(other.TryReserve(4096, out var foreign));
        Assert.Throws<InvalidDataException>(() => credit.Commit(foreign, 1));
        Assert.Throws<InvalidDataException>(() => credit.Cancel(foreign));
        Assert.Throws<InvalidDataException>(() => credit.Commit(token, 4097));
        Assert.Throws<InvalidDataException>(() => credit.Commit(token, 0));
        credit.Cancel(token);
        Assert.Throws<InvalidDataException>(() => credit.Cancel(token));
        Assert.Throws<InvalidDataException>(() => credit.Commit(token, 1));
    }

    [Fact]
    public void AcknowledgmentMustBeKnownCumulativeBoundaryAndCannotGoBackwards()
    {
        var credit = new ShellCreditWindow(5, 8);
        Assert.True(credit.TryReserve(3, out var first));
        Assert.Equal(3UL, credit.Commit(first, 3));
        Assert.True(credit.TryReserve(4096, out var partial));
        Assert.Equal(2, partial.ReservedUnits);
        Assert.Equal(5UL, credit.Commit(partial, 2));
        Assert.False(credit.TryReserve(1, out _));
        Assert.Throws<InvalidDataException>(() => credit.Acknowledge(4));
        credit.Acknowledge(5);
        Assert.Throws<InvalidDataException>(() => credit.Acknowledge(3));
        Assert.True(credit.TryReserve(5, out var all));
        Assert.Equal(5, all.ReservedUnits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationBeforeOrAfterRealDrainCancelsUnsentReservation(bool drainFirst)
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await ShellSessionTests.Open(owner);
        source.Channels[0].Feed(Encoding.UTF8.GetBytes("x"));
        await ShellSessionTests.Until(() => session.PendingOutputCharacters == 1);
        var credit = new ShellCreditWindow(4096, 1);
        Assert.True(credit.TryReserve(4096, out var unsent));
        if (drainFirst) Assert.Equal("x", session.DrainOutput(unsent.ReservedUnits));
        source.ReplaceTransport();
        Assert.Empty(session.DrainOutput(unsent.ReservedUnits));
        credit.Cancel(unsent);
        Assert.True(credit.TryReserve(4096, out var next));
        Assert.Equal(1UL, credit.Commit(next, 1));
        credit.Acknowledge(1);
        Assert.True(credit.TryReserve(4096, out _));
    }

    [Fact]
    public void OffsetOverflowFailsWithoutConsumingReservation()
    {
        var credit = new ShellCreditWindow(4096, 1);
        // Exercise unreachable-in-duration arithmetic without a production test seam.
        typeof(ShellCreditWindow).GetField("_sent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(credit, ulong.MaxValue);
        Assert.True(credit.TryReserve(1, out var token));
        Assert.Throws<InvalidDataException>(() => credit.Commit(token, 1));
        credit.Cancel(token);
        Assert.True(credit.TryReserve(1, out _));
    }
}
