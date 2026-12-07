using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

/// <summary>
/// Named pipe IPC server for communicating with the custom FileZilla client.
///
/// Architecture:
///   - Single named pipe in message mode (bidirectional)
///   - Dedicated reader thread: reads messages, dispatches to registered handlers
///   - Dedicated writer thread: drains an outgoing channel, writes to pipe
///   - Handlers enqueue responses via SendAsync — never write to the pipe directly
///   - This eliminates deadlocks: reader never blocks on write, writer never blocks on read
///
/// Usage in The Connector:
///   var server = new ConnectorIpcServer();
///   server.OnMessage("list", async (msg, id) => {
///       var entries = await MyBackend.ListDirectoryAsync(path);
///       await server.SendAsync(new { msg = "list_result", id, success = true, path, entries });
///   });
///   await server.StartAsync();
///   // ... launch filezilla.exe --ipc-pipe=<server.PipePath> ...
/// </summary>
public sealed class ConnectorIpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly NamedPipeServerStream _pipe;
    private readonly Channel<byte[]> _outgoing;
    private readonly Dictionary<string, Func<JsonElement, int, Task>> _handlers = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _disconnected = new();

    private Task? _readerTask;
    private Task? _writerTask;

    public string PipeName => _pipeName;
    public string PipePath => $@"\\.\pipe\{_pipeName}";
    public bool IsConnected => _pipe.IsConnected;

    public event EventHandler<MessageEventArgs>? MessageReceived;
    public event EventHandler<string>? MessageSent;
    public event EventHandler? Disconnected;

    public ConnectorIpcServer(string? pipeName = null)
    {
        _pipeName = pipeName ?? $"TheConnector_FZ_{Guid.NewGuid():N}";

        _pipe = new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Message,
            PipeOptions.Asynchronous,
            inBufferSize: 1048576,
            outBufferSize: 1048576);

        _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    }

    /// <summary>
    /// Register a handler for a specific message type.
    /// Handler receives the parsed JsonElement and the request id (0 if none).
    /// Handler should call SendAsync to enqueue responses.
    /// </summary>
    public void OnMessage(string messageType, Func<JsonElement, int, Task> handler)
    {
        _handlers[messageType] = handler;
    }

    /// <summary>
    /// Wait for the FileZilla client to connect, then start reader/writer loops.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _pipe.WaitForConnectionAsync(ct);
        _pipe.ReadMode = PipeTransmissionMode.Message;

        _readerTask = Task.Run(() => ReaderLoop(_cts.Token));
        _writerTask = Task.Run(() => WriterLoop(_cts.Token));
    }

    /// <summary>
    /// Enqueue a message to be sent to FileZilla. Never blocks.
    /// </summary>
    public ValueTask SendAsync(object data)
    {
        var json = JsonSerializer.Serialize(data);
        var bytes = Encoding.UTF8.GetBytes(json);
        return _outgoing.Writer.WriteAsync(bytes);
    }

    /// <summary>
    /// Wait until the pipe disconnects.
    /// </summary>
    public Task WaitForDisconnectAsync() => _disconnected.Task;

    public void Dispose()
    {
        _cts.Cancel();
        _outgoing.Writer.TryComplete();
        _pipe.Dispose();
        _cts.Dispose();
    }

    // === Reader loop: reads messages from pipe, dispatches to handlers ===

    private async Task ReaderLoop(CancellationToken ct)
    {
        var buffer = new byte[65536];

        try
        {
            while (!ct.IsCancellationRequested && _pipe.IsConnected)
            {
                int bytesRead = await _pipe.ReadAsync(buffer, ct);
                if (bytesRead == 0) break;

                var raw = Encoding.UTF8.GetString(buffer, 0, bytesRead);

                JsonElement root;
                try
                {
                    root = JsonDocument.Parse(raw).RootElement;
                }
                catch (JsonException)
                {
                    continue; // Malformed JSON, skip
                }

                var msgType = root.TryGetProperty("msg", out var mt) ? mt.GetString() ?? "" : "";
                var id = root.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0;

                // Raise event for logging
                MessageReceived?.Invoke(this, new MessageEventArgs(msgType, id, raw));

                // Dispatch to registered handler
                if (_handlers.TryGetValue(msgType, out var handler))
                {
                    // Run handler on thread pool to avoid blocking the reader.
                    // Handler sends responses via SendAsync which enqueues to the channel.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await handler(root, id);
                        }
                        catch (Exception ex)
                        {
                            // Handler error — send an error result if we have an id
                            if (id != 0)
                            {
                                await SendAsync(new { msg = "result", id, success = false, error = ex.Message });
                            }
                        }
                    }, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception) { }

        _outgoing.Writer.TryComplete();
        Disconnected?.Invoke(this, EventArgs.Empty);
        _disconnected.TrySetResult();
    }

    // === Writer loop: drains outgoing channel, writes to pipe ===

    private async Task WriterLoop(CancellationToken ct)
    {
        try
        {
            await foreach (var bytes in _outgoing.Reader.ReadAllAsync(ct))
            {
                if (!_pipe.IsConnected) break;

                await _pipe.WriteAsync(bytes, ct);
                await _pipe.FlushAsync(ct);

                // Raise event for logging
                var json = Encoding.UTF8.GetString(bytes);
                MessageSent?.Invoke(this, json);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception) { }
    }
}

public class MessageEventArgs : EventArgs
{
    public string Type { get; }
    public int Id { get; }
    public string RawJson { get; }

    public MessageEventArgs(string type, int id, string rawJson)
    {
        Type = type;
        Id = id;
        RawJson = rawJson;
    }
}
