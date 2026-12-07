using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.NativeShell;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public class ShellSessionTests
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ClosingOneShellOwnsOnlyItsChannelAndOtherOwnerRemainsUsable()
    {
        var source = new ControlledShellSource();
        var otherSource = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        await using var other = new ShellSessionOwner(otherSource);
        var one = await Open(owner);
        var two = await Open(owner);
        var three = await Open(other);
        one.Close();
        await one.Completion.WaitAsync(Deadline);
        Assert.True(source.Available);
        Assert.Equal(1, source.Channels[0].DisposeCount);
        Assert.True(two.TryQueueInput("a"));
        Assert.True(three.TryQueueInput("b"));
        await Until(() => source.Channels[1].WrittenText == "a" && otherSource.Channels[0].WrittenText == "b");
    }

    [Fact]
    public async Task CancelledBlockedConstructorKeepsReservationAndOpensAreSerialized()
    {
        using var gate = new ManualResetEventSlim();
        var source = new ControlledShellSource { OpenGate = gate };
        await using var owner = new ShellSessionOwner(source);
        using var cancel = new CancellationTokenSource();
        try
        {
            Assert.True(owner.TryOpen(80, 24, out var first, cancel.Token));
            await source.OpenEntered.Task.WaitAsync(Deadline);
            Assert.True(owner.TryOpen(80, 24, out var second));
            Assert.True(owner.TryOpen(80, 24, out var third));
            cancel.Cancel();
            await first!.Ended.WaitAsync(Deadline);
            Assert.False(first.Completion.IsCompleted);
            Assert.Equal(3, owner.ReservedCount);
            Assert.False(owner.TryOpen(80, 24, out _));
            Assert.Equal(1, source.OpenCalls);
            second!.Close();
            third!.Close();
        }
        finally { gate.Set(); }
        await Until(() => owner.ReservedCount == 0);
        Assert.Equal(1, source.OpenCalls);
        Assert.Equal(1, source.Channels[0].DisposeCount);
    }

    [Fact]
    public async Task LateOpenFromOldGenerationNeverPublishesOrAcceptsInput()
    {
        using var gate = new ManualResetEventSlim();
        var source = new ControlledShellSource { OpenGate = gate };
        await using var owner = new ShellSessionOwner(source);
        Assert.True(owner.TryOpen(80, 24, out var session));
        try
        {
            await source.OpenEntered.Task.WaitAsync(Deadline);
            source.ReplaceTransport(notify: false);
        }
        finally { gate.Set(); }
        Assert.False(await session!.Ready.WaitAsync(Deadline));
        await session.Completion.WaitAsync(Deadline);
        Assert.False(session.TryQueueInput("stale"));
        Assert.Equal(1, source.Channels[0].DisposeCount);
    }

    [Fact]
    public async Task PreCancelledOrDisconnectedOpenDoesNotReserveOrCallFactory()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        Assert.False(owner.TryOpen(80, 24, out _, new CancellationToken(true)));
        source.Available = false;
        Assert.False(owner.TryOpen(80, 24, out _));
        Assert.False(owner.TryOpen(0, 24, out _));
        Assert.Equal(0, owner.ReservedCount);
        Assert.Equal(0, source.OpenCalls);
    }

    [Fact]
    public async Task SerializedInputPreservesUtf8AcrossSurrogatesAndFlushesEachByteWrite()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        Assert.True(session.TryQueueInput("a\ud83d"));
        Assert.True(session.TryQueueInput("\ude00\u0003\u001b[A\r"));
        await Until(() => source.Channels[0].WrittenText == "a😀\u0003\u001b[A\r");
        Assert.Equal(source.Channels[0].WriteCalls, source.Channels[0].FlushCalls);
        Assert.Equal(0, source.Channels[0].OverlappingOperations);
    }

    [Fact]
    public async Task SplitUtf8OutputIsContinuouslyReadAndDrainNeverSplitsScalar()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        var channel = source.Channels[0];
        channel.Feed([0x61, 0xf0]);
        channel.Feed([0x9f]);
        channel.Feed([0x98, 0x80, 0x62]);
        await channel.WaitForReads(3);
        await Until(() => session.PendingOutputCharacters == 4);
        Assert.Equal("a", session.DrainOutput(2));
        Assert.Empty(session.DrainOutput(1));
        Assert.Equal("😀", session.DrainOutput(2));
        Assert.Equal("b", session.DrainOutput());
    }

    [Fact]
    public async Task DrainBudgetIsClampedTo32KiB()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        source.Channels[0].Feed(Encoding.UTF8.GetBytes(new string('x', 40000)));
        await Until(() => session.PendingOutputCharacters == 40000);
        Assert.Equal(32768, session.DrainOutput(int.MaxValue).Length);
        Assert.Equal(7232, session.DrainOutput().Length);
    }

    [Fact]
    public async Task OutputOverflowEndsOnlyOffendingShellAndDoesNotResumeAfterDroppingFragments()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var noisy = await Open(owner);
        var quiet = await Open(owner);
        source.Channels[0].Feed(Encoding.UTF8.GetBytes(new string('x', 1024 * 1024 + 1)));
        Assert.Contains("output", await noisy.Ended.WaitAsync(Deadline), StringComparison.OrdinalIgnoreCase);
        await noisy.Completion.WaitAsync(Deadline);
        Assert.Empty(noisy.DrainOutput());
        Assert.False(noisy.TryQueueInput("x"));
        Assert.True(quiet.TryQueueInput("still live"));
    }

    [Fact]
    public async Task InputOverflowClosesSeparatelyFromBlockedWriterAndDiscardsQueuedInput()
    {
        var source = new ControlledShellSource { BlockWrites = true };
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        Assert.True(session.TryQueueInput("in flight"));
        await source.Channels[0].WriteEntered.Task.WaitAsync(Deadline);
        Assert.True(session.TryQueueInput(new string('x', 65536)));
        Assert.False(session.TryQueueInput("overflow"));
        Assert.Contains("input", await session.Ended.WaitAsync(Deadline), StringComparison.OrdinalIgnoreCase);
        await session.Completion.WaitAsync(Deadline);
        Assert.Equal(1, source.Channels[0].WriteCalls);
        Assert.Equal(1, source.Channels[0].DisposeCount);
    }

    [Fact]
    public async Task ResizeCoalescesWhileWriterBlockedAndIgnoresInvalidDimensions()
    {
        var source = new ControlledShellSource { BlockWrites = true };
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        session.TryQueueInput("x");
        var channel = source.Channels[0];
        await channel.WriteEntered.Task.WaitAsync(Deadline);
        session.Resize(100, 30);
        session.Resize(120, 40);
        session.Resize(0, 10);
        session.Resize(10, -1);
        channel.ReleaseWrite.Set();
        await Until(() => channel.Resizes.Count == 1);
        Assert.Equal((120, 40), channel.Resizes.Single());
        Assert.Equal((80, 24), channel.InitialSize);
        Assert.Equal(0, channel.OverlappingOperations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EofOrReadErrorEndsAndCleansWithoutLeakingExceptionContent(bool error)
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        source.Channels[0].Finish(error);
        var reason = await session.Ended.WaitAsync(Deadline);
        await session.Completion.WaitAsync(Deadline);
        Assert.DoesNotContain("secret remote content", reason);
        Assert.NotEmpty(reason);
        Assert.False(session.TryQueueInput("x"));
    }

    [Fact]
    public async Task InvalidationRejectsBufferedOutputAndQueuedInputWithNoReconnectReplay()
    {
        var source = new ControlledShellSource { BlockWrites = true };
        await using var owner = new ShellSessionOwner(source);
        var old = await Open(owner);
        old.TryQueueInput("in flight");
        await source.Channels[0].WriteEntered.Task.WaitAsync(Deadline);
        old.TryQueueInput("must not replay");
        source.Channels[0].Feed(Encoding.UTF8.GetBytes("old output"));
        await Until(() => old.PendingOutputCharacters > 0);
        source.ReplaceTransport();
        Assert.Empty(old.DrainOutput());
        Assert.False(old.TryQueueInput("stale"));
        await old.Completion.WaitAsync(Deadline);
        source.BlockWrites = false;
        owner.NotifyTransportAvailable();
        var current = await Open(owner);
        current.TryQueueInput("new");
        await Until(() => source.Channels[1].WrittenText == "new");
        Assert.Equal(1, source.Channels[0].WriteCalls);
    }

    [Fact]
    public async Task ClosingReservationRemainsUntilChannelDisposalActuallyReturns()
    {
        using var gate = new ManualResetEventSlim();
        var source = new ControlledShellSource { CloseGate = gate };
        await using var owner = new ShellSessionOwner(source);
        var first = await Open(owner);
        await Open(owner);
        await Open(owner);
        try
        {
            first.Close();
            await source.Channels[0].CloseEntered.Task.WaitAsync(Deadline);
            Assert.Equal(3, owner.ReservedCount);
            Assert.False(owner.TryOpen(80, 24, out _));
        }
        finally { gate.Set(); }
        await first.Completion.WaitAsync(Deadline);
        Assert.Equal(2, owner.ReservedCount);
    }

    internal static async Task<ShellSession> Open(ShellSessionOwner owner)
    {
        Assert.True(owner.TryOpen(80, 24, out var session));
        Assert.True(await session!.Ready.WaitAsync(Deadline));
        return session;
    }

    [Fact]
    public async Task RepeatedOwnerDisposalReleasesOpenLaneOnlyAfterAllQueuedOpenersFinish()
    {
        using var gate = new ManualResetEventSlim();
        var source = new ControlledShellSource { OpenGate = gate };
        var owner = new ShellSessionOwner(source);
        var lane = (SemaphoreSlim)typeof(ShellSessionOwner).GetField("_openLane", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(owner)!;
        var handle = lane.AvailableWaitHandle.SafeWaitHandle;
        Assert.True(owner.TryOpen(80, 24, out var first));
        await source.OpenEntered.Task.WaitAsync(Deadline);
        Assert.True(owner.TryOpen(80, 24, out var second));
        Assert.True(owner.TryOpen(80, 24, out var third));
        var disposal = owner.DisposeAsync().AsTask();
        try
        {
            Assert.False(disposal.IsCompleted);
            Assert.False(handle.IsClosed);
            Assert.Same(disposal, owner.DisposeAsync().AsTask());
        }
        finally { gate.Set(); }
        await disposal.WaitAsync(Deadline);
        Assert.All(new[] { first!, second!, third! }, session => Assert.True(session.Completion.IsCompletedSuccessfully));
        Assert.True(handle.IsClosed);
        Assert.Same(disposal, owner.DisposeAsync().AsTask());
        Assert.Equal(1, source.OpenCalls);
    }

    [Fact]
    public async Task InvalidationDisablesNewOpensUntilAuthenticatedAvailabilityIsNotified()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        owner.Invalidate();
        Assert.False(owner.IsAvailable);
        Assert.False(owner.TryOpen(80, 24, out _));
        owner.NotifyTransportAvailable();
        Assert.True(owner.IsAvailable);
        await Open(owner);
    }

    [Fact]
    public async Task CancellationAtFactoryReturnDisposesResultWithoutPublishing()
    {
        using var cancel = new CancellationTokenSource();
        var source = new ControlledShellSource { AfterOpen = cancel.Cancel };
        await using var owner = new ShellSessionOwner(source);
        Assert.True(owner.TryOpen(80, 24, out var session, cancel.Token));
        Assert.False(await session!.Ready.WaitAsync(Deadline));
        await session.Completion.WaitAsync(Deadline);
        Assert.Equal(1, source.Channels[0].DisposeCount);
        Assert.Equal(0, owner.ReservedCount);
    }

    [Fact]
    public async Task FactoryErrorIsSanitizedAndReservationCanBeReused()
    {
        var source = new ControlledShellSource { FailOpen = true };
        await using var owner = new ShellSessionOwner(source);
        Assert.True(owner.TryOpen(80, 24, out var session));
        Assert.False(await session!.Ready.WaitAsync(Deadline));
        Assert.DoesNotContain("secret", await session.Ended.WaitAsync(Deadline));
        await session.Completion.WaitAsync(Deadline);
        Assert.Equal(0, owner.ReservedCount);
        source.FailOpen = false;
        await Open(owner);
    }

    [Fact]
    public async Task EofFlushesIncompleteUtf8AndPreservesFinalOutputForDrain()
    {
        var source = new ControlledShellSource();
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        source.Channels[0].Feed([0x61, 0xf0, 0x9f]);
        source.Channels[0].Finish(error: false);
        await session.Completion.WaitAsync(Deadline);
        Assert.Equal("a�", session.DrainOutput());
    }

    [Fact]
    public async Task WriteFailureIsSanitizedAndOnlyThatShellEnds()
    {
        var source = new ControlledShellSource { FailWrites = true };
        await using var owner = new ShellSessionOwner(source);
        var session = await Open(owner);
        session.TryQueueInput("x");
        Assert.DoesNotContain("secret", await session.Ended.WaitAsync(Deadline));
        await session.Completion.WaitAsync(Deadline);
        Assert.Equal(1, source.Channels[0].DisposeCount);
        Assert.True(owner.IsAvailable);
    }

    [Fact]
    public void RetainedEndedSessionDoesNotRetainOwnerOrTransport()
    {
        var (session, owner, source) = CreateCompletedSession();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(owner.IsAlive);
        Assert.False(source.IsAlive);
        GC.KeepAlive(session);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ShellSession, WeakReference, WeakReference) CreateCompletedSession()
    {
        var source = new ControlledShellSource();
        var owner = new ShellSessionOwner(source);
        var session = Open(owner).GetAwaiter().GetResult();
        session.Close();
        session.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
        owner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return (session, new WeakReference(owner), new WeakReference(source));
    }

    internal static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Deadline);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }
}
