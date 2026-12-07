namespace TheConnectorApp.NativeShell.Companion;

internal readonly record struct ShellOwnerSnapshot(bool Available, long Generation, long InvalidationRevision, int ReservedCount);
internal enum ShellEndReason : ushort
{
    Eof = 1, OpenFailed, ReadFailed, WriteFailed, Closed, Canceled,
    TransportChanged, InputLimit, OutputLimit, ConsumerStalled
}
internal readonly record struct ShellSessionEnd(ShellEndReason Reason, bool DiscardOutput);
internal enum ShellCompanionStopReason : uint
{
    UserClosed = 1, ContextRemoved, ApplicationExit, PipeFailed,
    ProtocolFailed, AuthenticationFailed, LaunchFailed
}
internal enum ShellFrameKind : ushort
{
    ClientHello = 1, ServerWelcome, Availability, PresentWindow, OpenRequest,
    OpenResult, SessionReady, SessionEnded, InputText, InputAccepted,
    Resize, CloseSession, CancelOpen, OutputText, OutputConsumed, CloseCompanion
}

// Reserved is a fixed zero word, not a variable header field. UUID values are
// serialized explicitly in RFC byte order; this record is never marshaled.
internal readonly record struct ShellFrameHeader(
    ShellFrameKind Kind, uint PayloadLength, Guid LaunchId, Guid SessionId,
    long Generation, long InvalidationRevision, ulong OpenRequestId, ulong TextOffset);
internal readonly record struct ShellFrame(ShellFrameHeader Header, ReadOnlyMemory<byte> Payload);
