using System.Buffers.Binary;
using System.IO;

namespace TheConnectorApp.NativeShell.Companion;

internal static class ShellWire
{
    public const int HeaderSize = 80;
    public const int MaximumTextBytes = 8192;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(5);

    public static byte[] EncodeHeader(ShellFrameHeader header)
    {
        ValidateHeader(header);
        var bytes = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x314c4853);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), (ushort)header.Kind);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), header.PayloadLength);
        header.LaunchId.TryWriteBytes(bytes.AsSpan(16, 16), bigEndian: true, out _);
        header.SessionId.TryWriteBytes(bytes.AsSpan(32, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(48), header.Generation);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(56), header.InvalidationRevision);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64), header.OpenRequestId);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(72), header.TextOffset);
        return bytes;
    }

    public static ShellFrameHeader ReadHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x314c4853 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) != 1 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]) != 0)
            throw new InvalidDataException("Invalid shell frame header.");
        var header = new ShellFrameHeader((ShellFrameKind)BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]), new Guid(bytes.Slice(16, 16), bigEndian: true),
            new Guid(bytes.Slice(32, 16), bigEndian: true), BinaryPrimitives.ReadInt64LittleEndian(bytes[48..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[56..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[64..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[72..]));
        ValidateHeader(header);
        return header;
    }

    public static async Task<ShellFrame> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = new byte[HeaderSize];
        // No idle timeout: the five-second assembly deadline begins at byte one.
        await stream.ReadExactlyAsync(bytes.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(FrameTimeout);
        try
        {
            await stream.ReadExactlyAsync(bytes.AsMemory(1), deadline.Token).ConfigureAwait(false);
            var header = ReadHeader(bytes);
            var payload = new byte[(int)header.PayloadLength]; // validated before bounded allocation
            await stream.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
            ValidatePayload(header, payload);
            return new(header, payload);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("Shell frame assembly timed out."); }
    }

    // The pipe owner provides its single writer; do not interleave calls on a stream.
    public static async Task WriteFrameAsync(Stream stream, ShellFrameHeader header,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = EncodeHeader(header);
        ValidatePayload(header, payload.Span);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(FrameTimeout);
        try
        {
            await stream.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
            await stream.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("Shell frame write timed out."); }
    }

    public static byte[] EncodeText(ReadOnlySpan<char> text)
    {
        if (text.Length > MaximumTextBytes / 2) throw new InvalidDataException("Shell text exceeds frame limit.");
        var bytes = new byte[text.Length * 2];
        for (int i = 0; i < text.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), text[i]);
        return bytes;
    }

    public static string DecodeText(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaximumTextBytes || payload.Length % 2 != 0) throw new InvalidDataException("Invalid shell text length.");
        var chars = new char[payload.Length / 2];
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(payload[(i * 2)..]);
        return new string(chars);
    }

    private static bool IsText(ShellFrameKind kind) => kind is ShellFrameKind.InputText or ShellFrameKind.OutputText;
    private static bool IsStream(ShellFrameKind kind) => IsText(kind) || kind is ShellFrameKind.InputAccepted or ShellFrameKind.OutputConsumed;

    private static void ValidateHeader(ShellFrameHeader header)
    {
        if (header.Kind is < ShellFrameKind.ClientHello or > ShellFrameKind.CloseCompanion || header.LaunchId == Guid.Empty)
            throw new InvalidDataException("Invalid shell frame identity or kind.");
        uint expected = header.Kind switch
        {
            ShellFrameKind.ServerWelcome => 16,
            ShellFrameKind.Availability or ShellFrameKind.OpenRequest or ShellFrameKind.SessionEnded or ShellFrameKind.Resize => 8,
            ShellFrameKind.OpenResult or ShellFrameKind.CloseCompanion => 4,
            ShellFrameKind.InputText or ShellFrameKind.OutputText => header.PayloadLength,
            _ => 0
        };
        if (header.PayloadLength != expected || (IsText(header.Kind)
            ? header.PayloadLength > MaximumTextBytes || header.PayloadLength % 2 != 0
            : header.PayloadLength > 256)) throw new InvalidDataException("Invalid shell payload length.");
        bool association = header.Kind is >= ShellFrameKind.OpenRequest and <= ShellFrameKind.OutputConsumed;
        bool session = association && header.Kind is not (ShellFrameKind.OpenRequest or ShellFrameKind.CancelOpen or ShellFrameKind.OpenResult);
        if ((!association && (header.OpenRequestId != 0 || header.SessionId != Guid.Empty)) ||
            (association && header.OpenRequestId == 0) || (session && header.SessionId == Guid.Empty) ||
            (header.Kind is ShellFrameKind.OpenRequest or ShellFrameKind.CancelOpen && header.SessionId != Guid.Empty) ||
            (!association && header.Kind != ShellFrameKind.Availability && (header.Generation != 0 || header.InvalidationRevision != 0)) ||
            (!IsStream(header.Kind) && header.TextOffset != 0))
            throw new InvalidDataException("Invalid shell header fields.");
    }

    private static void ValidatePayload(ShellFrameHeader header, ReadOnlySpan<byte> payload)
    {
        if ((uint)payload.Length != header.PayloadLength) throw new InvalidDataException("Shell payload length mismatch.");
        switch (header.Kind)
        {
            case ShellFrameKind.Availability:
                if (BinaryPrimitives.ReadUInt32LittleEndian(payload) > 1 || BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]) > 3)
                    throw new InvalidDataException("Invalid shell availability.");
                break;
            case ShellFrameKind.OpenRequest:
            case ShellFrameKind.Resize:
                if (BinaryPrimitives.ReadUInt32LittleEndian(payload) is < 1 or > 4096 || BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]) is < 1 or > 4096)
                    throw new InvalidDataException("Invalid shell dimensions.");
                break;
            case ShellFrameKind.OpenResult:
                uint result = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                if (result > 3 || (result == 0) != (header.SessionId != Guid.Empty))
                    throw new InvalidDataException("Invalid shell open result.");
                break;
            case ShellFrameKind.SessionEnded:
                if (BinaryPrimitives.ReadUInt16LittleEndian(payload) is < 1 or > 10 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]) > 1 || BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]) != 0)
                    throw new InvalidDataException("Invalid shell end result.");
                break;
            case ShellFrameKind.CloseCompanion:
                if (BinaryPrimitives.ReadUInt32LittleEndian(payload) is < 1 or > 7)
                    throw new InvalidDataException("Invalid shell stop reason.");
                break;
        }
    }
}
