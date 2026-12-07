using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TheConnectorApp.Modules.Ipc;

internal enum IpcSendStatus
{
    Sent,
    FrameTooLarge,
    Cancelled,
    Unavailable,
    Failed,
}

/// <summary>
/// The pipe-host surface IpcSession and TransferWorker consume. Extracted
/// from the sealed concrete IpcPipeHost so tests can supply a fake pipe
/// without subclassing — IpcPipeHost stays sealed because its named-pipe
/// lifecycle is not meant to be overridden by production code.
///
/// The interface covers BOTH:
/// - Worker-side usage (TransferWorker): Inbound, HostToken, Send<T>,
///   SendBlocking<T>, SendAsync<T>.
/// - Session lifecycle (IpcSession): StartAsync, IsConnected, DisposeAsync
///   (the last via IAsyncDisposable).
///
/// Including the lifecycle methods matters because IpcSession._host is
/// typed as IIpcPipeHost — if lifecycle were omitted, calls like
/// `await _host.StartAsync()` wouldn't compile.
/// </summary>
internal interface IIpcPipeHost : IAsyncDisposable
{
    /// <summary>Reader for inbound frames drained by TransferWorker.</summary>
    ChannelReader<JsonDocument> Inbound { get; }

    /// <summary>Cancelled when the pipe is torn down.</summary>
    CancellationToken HostToken { get; }

    /// <summary>True once the handshake completes and pumps are running.</summary>
    bool IsConnected { get; }

    /// <summary>Wait for the FileZilla child to connect + complete the hello/welcome handshake.</summary>
    Task StartAsync();

    /// <summary>Queue an outbound frame non-blocking. Returns true on enqueue.</summary>
    bool Send<T>(T frame) where T : class;

    /// <summary>Queue an outbound frame and block until it's in the writer queue.</summary>
    bool SendBlocking<T>(T frame, CancellationToken ct) where T : class;

    /// <summary>
    /// Queue a required outbound frame and retain the failure category. Callers
    /// that can produce an unbounded reply use this to send a bounded correlated
    /// failure when the successful reply exceeds the protocol ceiling.
    /// </summary>
    IpcSendStatus SendBlockingWithStatus<T>(T frame, CancellationToken ct) where T : class;

    /// <summary>Async queue an outbound frame.</summary>
    ValueTask<bool> SendAsync<T>(T frame, CancellationToken ct) where T : class;
}
