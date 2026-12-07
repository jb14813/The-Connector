using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

// A real OS-authenticated same-process peer, not a signed/cross-process launch fixture.
[Collection(CredentialStoreTestCollection.Name)]
public class ShellBrokerTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedReaderFrameWaitsForPhysicalCleanupWithoutInvalidatingOwner(bool malformedPayload)
    {
        using var gate = new ManualResetEventSlim();
        await using var peer = await BrokerPeer.Create(new ControlledShellSource { CloseGate = gate });
        Task cleanup;
        try
        {
            await peer.Open(1);
            await peer.Next(ShellFrameKind.SessionReady);
            var header = ShellWire.EncodeHeader(new(ShellFrameKind.OpenRequest, 8, peer.Pipe.LaunchId,
                Guid.Empty, 1, 0, 2, 0));
            if (!malformedPayload) header[0] ^= 0xff;
            // Deliberate wire corruption is fixture-only, after real OS authentication.
            await peer.Client.WriteAsync(header);
            if (malformedPayload) await peer.Client.WriteAsync(new byte[8]); // invalid zero dimensions
            await peer.Source.Channels[0].CloseEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            await peer.Broker.Quiesced.WaitAsync(ShellSessionTests.Deadline);
            cleanup = peer.Broker.DisposeAsync().AsTask();
            await Task.WhenAny(cleanup, Task.Delay(100));
            Assert.False(cleanup.IsCompleted);
            Assert.False(peer.Run.IsCompleted);
            Assert.Equal(ShellCompanionStopReason.ProtocolFailed, peer.Broker.StopReason);
            Assert.Equal(1, peer.Context.ShellSessions.ReservedCount);
            Assert.True(peer.Context.ShellSessions.IsAvailable);
        }
        finally { gate.Set(); }
        await cleanup.WaitAsync(ShellSessionTests.Deadline);
        await peer.Run.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(1, peer.Source.OpenCalls);
        Assert.Equal(1, peer.Source.Channels[0].DisposeCount);
        Assert.Equal(0, peer.Context.ShellSessions.ReservedCount);
        Assert.True(peer.Context.ShellSessions.IsAvailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FastReadyThenEofOrReadErrorAnnouncesReadyBeforeFinalOutput(bool error)
    {
        var source = new ControlledShellSource();
        source.AfterOpen = () =>
        {
            source.Channels[^1].Feed(System.Text.Encoding.UTF8.GetBytes("startup"));
            source.Channels[^1].Finish(error);
        };
        await using var peer = await BrokerPeer.Create(source);
        for (ulong id = 1; id <= 10; id++)
        {
            var opened = await peer.Open(id);
            var output = await peer.Next(ShellFrameKind.OutputText);
            Assert.Contains(peer.Seen, frame => frame.Header.Kind == ShellFrameKind.SessionReady && frame.Header.SessionId == opened.Header.SessionId);
            Assert.Equal("startup", ShellWire.DecodeText(output.Payload.Span));
            await peer.Send(ShellFrameKind.OutputConsumed, id, opened.Header.SessionId, offset: output.Header.TextOffset);
            var ended = await peer.Next(ShellFrameKind.SessionEnded);
            Assert.Equal((ushort)(error ? ShellEndReason.ReadFailed : ShellEndReason.Eof), BinaryPrimitives.ReadUInt16LittleEndian(ended.Payload.Span));
            Assert.Equal(0, ended.Payload.Span[2]);
        }
    }

    [Fact]
    public async Task EofWaitsForAllEightInFlightFramesAndFinalTailAcknowledgment()
    {
        await using var peer = await BrokerPeer.Create();
        var opened = await peer.Open(1); await peer.Next(ShellFrameKind.SessionReady);
        peer.Source.Channels[0].Feed(System.Text.Encoding.UTF8.GetBytes(new string('x', 40000)));
        peer.Source.Channels[0].Finish(false);
        for (ulong n = 1; n <= 8; n++)
            Assert.Equal(n * 4096, (await peer.Next(ShellFrameKind.OutputText)).Header.TextOffset);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.Next(ShellFrameKind.OutputText, TimeSpan.FromMilliseconds(100)));
        Assert.DoesNotContain(peer.Seen, f => f.Header.Kind == ShellFrameKind.SessionEnded);
        await peer.Send(ShellFrameKind.OutputConsumed, 1, opened.Header.SessionId, offset: 4096);
        Assert.Equal(36864ul, (await peer.Next(ShellFrameKind.OutputText)).Header.TextOffset);
        await peer.Send(ShellFrameKind.OutputConsumed, 1, opened.Header.SessionId, offset: 36864);
        Assert.Equal(40000ul, (await peer.Next(ShellFrameKind.OutputText)).Header.TextOffset);
        Assert.DoesNotContain(peer.Seen, f => f.Header.Kind == ShellFrameKind.SessionEnded);
        await peer.Send(ShellFrameKind.OutputConsumed, 1, opened.Header.SessionId, offset: 40000);
        var ended = await peer.Next(ShellFrameKind.SessionEnded);
        Assert.Equal((ushort)ShellEndReason.Eof, BinaryPrimitives.ReadUInt16LittleEndian(ended.Payload.Span));
        Assert.Equal(0, ended.Payload.Span[2]);
        Assert.Equal(0, peer.Context.ShellSessions.ReservedCount);
    }

    [Fact]
    public async Task BrokerLifetimeIncludesItsPendingReaderAndDisposeCancelsIt()
    {
        await using var peer = await BrokerPeer.Create();
        peer.Broker.Revoke(ShellCompanionStopReason.UserClosed);
        await peer.Broker.Quiesced.WaitAsync(ShellSessionTests.Deadline);
        await peer.Broker.DisposeAsync();
        Assert.False(peer.Pipe.IsAuthenticated);
        Assert.True(peer.Run.IsCompleted);
    }

    [Fact]
    public async Task FutureSnapshotRevokesProtocolWithoutOpeningTransport()
    {
        await using var peer = await BrokerPeer.Create();
        await peer.SendHeader(new(ShellFrameKind.OpenRequest, 8, peer.Pipe.LaunchId, Guid.Empty, 99, 0, 1, 0), BrokerPeer.Size);
        await peer.Broker.Quiesced.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(ShellCompanionStopReason.ProtocolFailed, peer.Broker.StopReason);
        Assert.Equal(0, peer.Source.OpenCalls);
        Assert.True(peer.Context.ShellSessions.IsAvailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidSessionAssociationOrCreditRevokesOnlyLaunch(bool association)
    {
        await using var peer = await BrokerPeer.Create();
        var opened = await peer.Open(1);
        await peer.Next(ShellFrameKind.SessionReady);
        await peer.Send(ShellFrameKind.OutputConsumed, 1, association ? Guid.NewGuid() : opened.Header.SessionId, offset: 1);
        await peer.Broker.Quiesced.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(ShellCompanionStopReason.ProtocolFailed, peer.Broker.StopReason);
        Assert.True(peer.Context.ShellSessions.IsAvailable);
    }

    [Fact]
    public async Task TwoPresentationsShareThreePhysicalReservations()
    {
        await using var first = await BrokerPeer.Create();
        await using var second = await BrokerPeer.Create(first.Source, first.Context);
        await first.Open(1); await first.Open(2); await second.Open(1);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian((await second.Open(2)).Payload.Span));
        Assert.Equal(3, first.Source.OpenCalls);
    }

    [Fact]
    public async Task OneByteFramesPreserveTextAndThreeBusyStreamsMakeProgress()
    {
        await using var peer = await BrokerPeer.Create();
        peer.Fragment = true;
        var opened = new List<ShellFrame>();
        for (ulong id = 1; id <= 3; id++) { opened.Add(await peer.Open(id)); await peer.Next(ShellFrameKind.SessionReady); }
        for (int n = 0; n < 3; n++) peer.Source.Channels[n].Feed(System.Text.Encoding.UTF8.GetBytes(new string((char)('a' + n), 8192)));
        var progress = new HashSet<Guid>();
        for (int n = 0; n < 6; n++)
        {
            var output = await peer.Next(ShellFrameKind.OutputText);
            progress.Add(output.Header.SessionId);
            await peer.Send(ShellFrameKind.OutputConsumed, output.Header.OpenRequestId, output.Header.SessionId, offset: output.Header.TextOffset);
        }
        Assert.Equal(3, progress.Count);
        await peer.Send(ShellFrameKind.InputText, 1, opened[0].Header.SessionId, ShellWire.EncodeText("a\0\uD83D"), 3);
        await peer.Next(ShellFrameKind.InputAccepted);
        await peer.Send(ShellFrameKind.InputText, 1, opened[0].Header.SessionId, ShellWire.EncodeText("\uDE80"), 4);
        await peer.Next(ShellFrameKind.InputAccepted);
        await ShellSessionTests.Until(() => peer.Source.Channels[0].WrittenText == "a\0\uD83D\uDE80");
    }

    [Fact]
    public async Task BlockedInputOverflowEndsOnlyItsSession()
    {
        await using var peer = await BrokerPeer.Create(new ControlledShellSource { BlockWrites = true });
        var first = await peer.Open(1); await peer.Next(ShellFrameKind.SessionReady);
        for (ulong n = 1; n <= 17; n++)
        {
            await peer.Send(ShellFrameKind.InputText, 1, first.Header.SessionId, ShellWire.EncodeText(new string('x', 4096)), n * 4096);
            await peer.Next(ShellFrameKind.InputAccepted);
            if (n == 1) await peer.Source.Channels[0].WriteEntered.Task.WaitAsync(ShellSessionTests.Deadline);
        }
        // One dequeued in-flight write plus the owner's exact 65536 pending units.
        await peer.Send(ShellFrameKind.InputText, 1, first.Header.SessionId, ShellWire.EncodeText("x"), 69633);
        var ended = await peer.Next(ShellFrameKind.SessionEnded);
        Assert.Equal((ushort)ShellEndReason.InputLimit, BinaryPrimitives.ReadUInt16LittleEndian(ended.Payload.Span));
        Assert.True(peer.Context.ShellSessions.IsAvailable);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian((await peer.Open(2)).Payload.Span));
    }

    [Fact]
    public async Task ReadyDeadlineDoesNotReleaseBlockedConstructorReservation()
    {
        using var gate = new ManualResetEventSlim();
        await using var peer = await BrokerPeer.Create(new ControlledShellSource { OpenGate = gate });
        try
        {
            await peer.Open(1);
            var ended = await peer.Next(ShellFrameKind.SessionEnded, TimeSpan.FromSeconds(20));
            Assert.Equal((ushort)ShellEndReason.ConsumerStalled, BinaryPrimitives.ReadUInt16LittleEndian(ended.Payload.Span));
            Assert.Equal(1, peer.Context.ShellSessions.ReservedCount);
            Assert.Equal(1, peer.Source.OpenCalls);
        }
        finally { gate.Set(); }
        await ShellSessionTests.Until(() => peer.Context.ShellSessions.ReservedCount == 0);
        Assert.Equal(1, peer.Source.Channels[0].DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithheldCreditEndsOnlyStalledSessionIncludingCompletedEof(bool eof)
    {
        await using var peer = await BrokerPeer.Create();
        await peer.Open(1); await peer.Next(ShellFrameKind.SessionReady);
        peer.Source.Channels[0].Feed(System.Text.Encoding.UTF8.GetBytes("held"));
        if (eof) peer.Source.Channels[0].Finish(false);
        await peer.Next(ShellFrameKind.OutputText);
        var ended = await peer.Next(ShellFrameKind.SessionEnded, TimeSpan.FromSeconds(35));
        Assert.Equal((ushort)ShellEndReason.ConsumerStalled, BinaryPrimitives.ReadUInt16LittleEndian(ended.Payload.Span));
        Assert.Equal(1, ended.Payload.Span[2]);
        Assert.True(peer.Context.ShellSessions.IsAvailable);
    }
    [Fact]
    public async Task ReservationPrecedesReadyAndDuplicateDoesNotOpenAgain()
    {
        await using var peer = await BrokerPeer.Create();
        var opened = await peer.Open(1);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(opened.Payload.Span));
        await peer.Next(ShellFrameKind.SessionReady);
        await peer.Send(ShellFrameKind.OpenRequest, 1, payload: BrokerPeer.Size);
        await peer.Send(ShellFrameKind.InputText, 1, opened.Header.SessionId, ShellWire.EncodeText("hello"), 5);
        await peer.Next(ShellFrameKind.InputAccepted);
        await ShellSessionTests.Until(() => peer.Source.Channels[0].WrittenText == "hello");
        Assert.Equal(1, peer.Source.OpenCalls);
    }

    [Fact]
    public async Task CancelDuringConstructorNeverBecomesReadyAndKeepsPhysicalReservation()
    {
        using var gate = new ManualResetEventSlim();
        await using var peer = await BrokerPeer.Create(new ControlledShellSource { OpenGate = gate });
        try
        {
            await peer.Open(1);
            await peer.Source.OpenEntered.Task.WaitAsync(ShellSessionTests.Deadline);
            await peer.Send(ShellFrameKind.CancelOpen, 1);
            var ended = await peer.Next(ShellFrameKind.SessionEnded);
            Assert.Equal((ushort)ShellEndReason.Canceled, BinaryPrimitives.ReadUInt16LittleEndian(ended.Payload.Span));
            Assert.Equal(1, peer.Context.ShellSessions.ReservedCount);
        }
        finally { gate.Set(); }
        await ShellSessionTests.Until(() => peer.Context.ShellSessions.ReservedCount == 0);
        Assert.Equal(1, peer.Source.Channels[0].DisposeCount);
        Assert.DoesNotContain(peer.Seen, f => f.Header.Kind == ShellFrameKind.SessionReady);
    }

    [Fact]
    public async Task EofRecordsConsumeCapacityUntilFinalCreditAndInvalidationDiscardsCompletedDrain()
    {
        await using var peer = await BrokerPeer.Create();
        var sessions = new List<ShellFrame>();
        for (ulong id = 1; id <= 3; id++)
        {
            sessions.Add(await peer.Open(id));
            await peer.Next(ShellFrameKind.SessionReady);
            peer.Source.Channels[(int)id - 1].Feed(System.Text.Encoding.UTF8.GetBytes("final"));
            peer.Source.Channels[(int)id - 1].Finish(false);
            await peer.Next(ShellFrameKind.OutputText);
        }
        await ShellSessionTests.Until(() => peer.Context.ShellSessions.ReservedCount == 0);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian((await peer.Open(4)).Payload.Span));
        Assert.Equal(3, peer.Source.OpenCalls);
        await peer.Send(ShellFrameKind.OutputConsumed, 1, sessions[0].Header.SessionId, offset: 5);
        var eof = await peer.Next(ShellFrameKind.SessionEnded);
        Assert.Equal(0, eof.Payload.Span[2]);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian((await peer.Open(5)).Payload.Span));
        peer.Context.RequestDisconnect();
        for (int n = 0; n < 3; n++)
        {
            var ended = await peer.Next(ShellFrameKind.SessionEnded);
            Assert.Equal(1, ended.Payload.Span[2]);
        }
        Assert.Equal(4, peer.Source.OpenCalls);
    }

    [Fact]
    public async Task StaleSnapshotCannotOpenAfterReconnectAndAnotherContextIsUnaffected()
    {
        await using var peer = await BrokerPeer.Create();
        await using var other = await BrokerPeer.Create();
        peer.Source.ReplaceTransport();
        peer.Context.ShellSessions.NotifyTransportAvailable();
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian((await peer.Open(1)).Payload.Span));
        Assert.Equal(0, peer.Source.OpenCalls);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian((await other.Open(1)).Payload.Span));
        Assert.True(other.Context.ShellSessions.IsAvailable);
        Assert.Equal(1, other.Source.OpenCalls);
    }

    [Fact]
    public async Task PipeFailureClosesOnlyItsSessionsWithoutInvalidatingParent()
    {
        using var gate = new ManualResetEventSlim();
        await using var peer = await BrokerPeer.Create(new ControlledShellSource { CloseGate = gate });
        await peer.Open(1);
        await peer.Next(ShellFrameKind.SessionReady);
        peer.Client.Dispose();
        try
        {
            await peer.Broker.Quiesced.WaitAsync(ShellSessionTests.Deadline);
            Assert.True(peer.Context.ShellSessions.IsAvailable);
            Assert.Equal(1, peer.Context.ShellSessions.ReservedCount);
            Assert.False(peer.Run.IsCompleted);
        }
        finally { gate.Set(); }
        await peer.Run.WaitAsync(ShellSessionTests.Deadline);
        Assert.Equal(1, peer.Source.Channels[0].DisposeCount);
    }
}

internal sealed class BrokerPeer : IAsyncDisposable
{
    internal static readonly byte[] Size = [80, 0, 0, 0, 24, 0, 0, 0];
    internal readonly ControlledShellSource Source;
    internal readonly ConnectionContext Context;
    internal readonly ShellBroker Broker;
    internal readonly NamedPipeClientStream Client;
    internal readonly ShellPipe Pipe;
    internal readonly Task Run;
    internal readonly List<ShellFrame> Seen = [];
    private readonly Guid launch;
    private readonly ShellOwnerSnapshot snapshot;
    private readonly bool ownsContext;
    internal bool Fragment;
    private BrokerPeer(ControlledShellSource source, ConnectionContext context, ShellPipe pipe, NamedPipeClientStream client, bool ownsContext)
    {
        Source = source; Context = context; Pipe = pipe; Client = client; launch = pipe.LaunchId;
        this.ownsContext = ownsContext;
        snapshot = context.ShellSessions.GetSnapshot();
        Broker = new(context, Guid.NewGuid(), launch, context.ShellSessions);
        Run = Broker.RunAsync(pipe, CancellationToken.None);
    }
    internal static async Task<BrokerPeer> Create(ControlledShellSource? source = null, ConnectionContext? sharedContext = null)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var context = sharedContext ?? new ConnectionContext(null, new ProcessLauncherModule(messaging, new TestProcessStarter().Start),
            new PortManager(), shellSource: source ??= new());
        var launch = Guid.NewGuid();
        var pipe = ShellPipe.Create(launch);
        var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var current = ShellCompanionProcess.Native.OpenProcess(0x101000, false, (uint)Environment.ProcessId);
        var authenticate = pipe.AuthenticateAsync(current, ShellCompanionProcess.Native.CreationTime(current), Guid.NewGuid(), CancellationToken.None);
        await client.ConnectAsync(10000);
        await ShellWire.WriteFrameAsync(client, new(ShellFrameKind.ClientHello, 0, launch, Guid.Empty, 0, 0, 0, 0), ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        await ShellWire.ReadFrameAsync(client, CancellationToken.None);
        await authenticate;
        return new(source!, context, pipe, client, sharedContext is null);
    }
    internal Task Send(ShellFrameKind kind, ulong id, Guid session = default, byte[]? payload = null, ulong offset = 0)
    {
        payload ??= [];
        return SendHeader(new(kind, (uint)payload.Length, launch, session, snapshot.Generation,
            snapshot.InvalidationRevision, id, offset), payload);
    }
    internal async Task SendHeader(ShellFrameHeader header, byte[] payload)
    {
        if (!Fragment) { await ShellWire.WriteFrameAsync(Client, header, payload, CancellationToken.None); return; }
        foreach (var value in ShellWire.EncodeHeader(header)) await Client.WriteAsync(new byte[] { value });
        foreach (var value in payload) await Client.WriteAsync(new byte[] { value });
    }
    internal async Task<ShellFrame> Open(ulong id)
    {
        await Send(ShellFrameKind.OpenRequest, id, payload: Size);
        return await Next(ShellFrameKind.OpenResult);
    }
    internal async Task<ShellFrame> Next(ShellFrameKind kind, TimeSpan? timeout = null)
    {
        using var deadline = new CancellationTokenSource(timeout ?? ShellSessionTests.Deadline);
        while (true)
        {
            var frame = await ShellWire.ReadFrameAsync(Client, deadline.Token);
            Seen.Add(frame);
            if (frame.Header.Kind == kind) return frame;
        }
    }
    public async ValueTask DisposeAsync()
    {
        Broker.Revoke(ShellCompanionStopReason.UserClosed);
        Client.Dispose(); Pipe.Dispose();
        await Broker.DisposeAsync();
        if (ownsContext) Context.Dispose();
    }
}
