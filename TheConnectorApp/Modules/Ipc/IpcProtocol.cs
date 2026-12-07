namespace TheConnectorApp.Modules.Ipc;

internal static class IpcProtocolLimits
{
    // One logical JSON document per message-mode pipe write. Both receivers
    // and every sender use this same ceiling so a peer never begins a write
    // the other side is required to reject.
    public const int MaxFrameBytes = 64 * 1024 * 1024;
}

/// <summary>
/// Message type discriminators The Connector actively sends or handles for the
/// custom FileZilla IPC protocol. Values that are used here must stay in sync
/// with src/engine/connector/protocol.h in the FileZilla build.
/// </summary>
internal static class IpcMsg
{
    // FileZilla -> Connector
    public const string Hello           = "hello";
    public const string SessionAck      = "session_ack";
    public const string List            = "list";
    public const string Download        = "download";
    public const string Upload          = "upload";
    public const string Delete          = "delete";
    public const string Rmdir           = "rmdir";
    public const string Mkdir           = "mkdir";
    public const string Rename          = "rename";
    public const string Chmod           = "chmod";
    public const string FileExistsReply = "file_exists_reply";
    public const string Cancel          = "cancel";

    // Legacy receive-only advisory inputs. Current FZConnector does not emit
    // them; keep accepting them as no-ops for older sidecar compatibility.
    public const string QueuePause      = "queue_pause";
    public const string QueueResume     = "queue_resume";

    // Connector -> FileZilla
    public const string Welcome          = "welcome";
    public const string OpenSession      = "open_session";
    public const string ListResult       = "list_result";
    public const string Result           = "result";
    public const string TransferProgress = "transfer_progress";
    public const string TransferDone     = "transfer_done";
    public const string FileExists       = "file_exists";
    public const string Log              = "log";
    public const string RemoteStateChanged = "remote_state_changed";
}

/// <summary>
/// Values accepted for <c>file_exists_reply.action</c>. Must match the mapping in
/// CConnectorControlSocket::SetAsyncRequestReply (connector_socket.cpp).
/// </summary>
internal static class IpcFileExistsAction
{
    public const string Skip                 = "skip";
    public const string Overwrite            = "overwrite";
    public const string OverwriteNewer       = "overwrite_newer";
    public const string OverwriteSize        = "overwrite_size";
    public const string OverwriteSizeOrNewer = "overwrite_size_or_newer";
    public const string Resume               = "resume";
    public const string Rename               = "rename";
}

/// <summary>
/// <c>log.level</c> values this connector actively sends. Must match
/// CConnectorControlSocket::HandleLog.
/// </summary>
internal static class IpcLogLevel
{
    public const string Status = "status";
    public const string Error  = "error";
}
