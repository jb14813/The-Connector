using System.Text.Json;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Dispatches raw inbound <see cref="JsonDocument"/> frames from <see cref="IpcPipeHost.Inbound"/>
/// to a strongly-typed visitor.
///
/// We don't use <see cref="JsonDerivedType"/> polymorphic deserialization because the wire
/// format uses a free-form <c>"msg"</c> discriminator with no fixed enum, and the C++ side
/// is the source of truth — coupling System.Text.Json's polymorphism subsystem to it would
/// add brittle attribute plumbing for zero gain.
///
/// Pattern: peek at <c>"msg"</c>, deserialize into the matching record, dispatch to a
/// virtual method on the visitor. The visitor (typically <c>TransferWorker</c>) overrides
/// only the methods it cares about. Unknown frames are routed to <see cref="OnUnknown"/>.
/// </summary>
internal abstract class IpcInboundVisitor
{
    public virtual void OnHello(HelloFrame frame) { }
    public virtual void OnSessionAck(SessionAckFrame frame) { }
    public virtual void OnList(ListFrame frame) { }
    public virtual void OnDownload(DownloadFrame frame) { }
    public virtual void OnUpload(UploadFrame frame) { }
    public virtual void OnDelete(DeleteFrame frame) { }
    public virtual void OnRmdir(RmdirFrame frame) { }
    public virtual void OnMkdir(MkdirFrame frame) { }
    public virtual void OnRename(RenameFrame frame) { }
    public virtual void OnChmod(ChmodFrame frame) { }
    public virtual void OnFileExistsReply(FileExistsReplyFrame frame) { }
    public virtual void OnCancel(CancelFrame frame) { }
    public virtual void OnQueuePause(QueuePauseFrame frame) { }
    public virtual void OnQueueResume(QueueResumeFrame frame) { }
    public virtual void OnUnknown(string msgType, JsonDocument document) { }
}

internal static class IpcInboundReader
{
    /// <summary>
    /// Reads <paramref name="document"/>'s <c>"msg"</c> field, deserializes into the
    /// matching DTO, and dispatches to <paramref name="visitor"/>.
    /// </summary>
    public static void Dispatch(JsonDocument document, IpcInboundVisitor visitor)
    {
        if (!document.RootElement.TryGetProperty("msg", out var msgEl) || msgEl.ValueKind != JsonValueKind.String)
        {
            var dumpRaw = document.RootElement.GetRawText();
            if (dumpRaw.Length > 500) dumpRaw = dumpRaw.Substring(0, 500) + "...";
            visitor.OnUnknown($"(missing msg field) raw={dumpRaw}", document);
            return;
        }
        var msg = msgEl.GetString() ?? "";
        var raw = document.RootElement.GetRawText();

        switch (msg)
        {
            case IpcMsg.Hello:
                visitor.OnHello(JsonSerializer.Deserialize<HelloFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.SessionAck:
                visitor.OnSessionAck(JsonSerializer.Deserialize<SessionAckFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.List:
                visitor.OnList(JsonSerializer.Deserialize<ListFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Download:
                visitor.OnDownload(JsonSerializer.Deserialize<DownloadFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Upload:
                visitor.OnUpload(JsonSerializer.Deserialize<UploadFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Delete:
                visitor.OnDelete(JsonSerializer.Deserialize<DeleteFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Rmdir:
                visitor.OnRmdir(JsonSerializer.Deserialize<RmdirFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Mkdir:
                visitor.OnMkdir(JsonSerializer.Deserialize<MkdirFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Rename:
                visitor.OnRename(JsonSerializer.Deserialize<RenameFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Chmod:
                visitor.OnChmod(JsonSerializer.Deserialize<ChmodFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.FileExistsReply:
                visitor.OnFileExistsReply(JsonSerializer.Deserialize<FileExistsReplyFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.Cancel:
                visitor.OnCancel(JsonSerializer.Deserialize<CancelFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.QueuePause:
                visitor.OnQueuePause(JsonSerializer.Deserialize<QueuePauseFrame>(raw, IpcJson.Options)!);
                break;
            case IpcMsg.QueueResume:
                visitor.OnQueueResume(JsonSerializer.Deserialize<QueueResumeFrame>(raw, IpcJson.Options)!);
                break;
            default:
                visitor.OnUnknown(msg, document);
                break;
        }
    }
}
