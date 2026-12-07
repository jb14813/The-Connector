using System.Text.Json.Serialization;

namespace TheConnectorApp.Modules.Ipc;

// ===========================================================================
// Inbound frames (FileZilla -> Connector)
//
// Every frame carries a "msg" field whose value is one of the IpcMsg.* constants.
// The reader dispatches on "msg" and deserializes into the matching record.
// ===========================================================================

internal sealed record HelloFrame(
    [property: JsonPropertyName("msg")]     string Msg,
    [property: JsonPropertyName("version")] int Version);

internal sealed record SessionAckFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("session_id")] string SessionId);

internal sealed record ListFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("path")]       string Path);

internal sealed record DownloadFrame(
    [property: JsonPropertyName("msg")]         string Msg,
    [property: JsonPropertyName("id")]          int Id,
    [property: JsonPropertyName("session_id")]  string SessionId,
    [property: JsonPropertyName("remote_path")] string RemotePath,
    [property: JsonPropertyName("local_path")]  string LocalPath);

internal sealed record UploadFrame(
    [property: JsonPropertyName("msg")]         string Msg,
    [property: JsonPropertyName("id")]          int Id,
    [property: JsonPropertyName("session_id")]  string SessionId,
    [property: JsonPropertyName("remote_path")] string RemotePath,
    [property: JsonPropertyName("local_path")]  string LocalPath);

internal sealed record DeleteFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("path")]       string Path,
    [property: JsonPropertyName("files")]      IReadOnlyList<string> Files);

internal sealed record RmdirFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("path")]       string Path,
    [property: JsonPropertyName("dir")]        string Dir);

internal sealed record MkdirFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("path")]       string Path);

internal sealed record RenameFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("from_path")]  string FromPath,
    [property: JsonPropertyName("from_name")]  string FromName,
    [property: JsonPropertyName("to_path")]    string ToPath,
    [property: JsonPropertyName("to_name")]    string ToName);

internal sealed record ChmodFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("path")]       string Path,
    [property: JsonPropertyName("file")]       string File,
    [property: JsonPropertyName("perms")]      string Perms);

internal sealed record FileExistsReplyFrame(
    [property: JsonPropertyName("msg")]      string Msg,
    [property: JsonPropertyName("id")]       int Id,
    [property: JsonPropertyName("action")]   string Action,
    [property: JsonPropertyName("new_name")] string? NewName);

internal sealed record CancelFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("session_id")] string SessionId);

// Legacy receive-only advisory frames. Current FZConnector does not emit
// these; the visitor keeps them as no-ops for older sidecar compatibility.
internal sealed record QueuePauseFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("session_id")] string? SessionId);

internal sealed record QueueResumeFrame(
    [property: JsonPropertyName("msg")]        string Msg,
    [property: JsonPropertyName("session_id")] string? SessionId);


// ===========================================================================
// Outbound frames (Connector -> FileZilla)
//
// Outbound records declare "msg" as a computed property so callers construct
// them with payload data only — the discriminator is always correct.
// Null fields (e.g. Error when Success=true) are omitted via
// JsonIgnoreCondition.WhenWritingNull in IpcJson.Options.
// ===========================================================================

internal sealed record WelcomeFrame(
    [property: JsonPropertyName("version")] int Version)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.Welcome;
}

internal sealed record OpenSessionFrame(
    [property: JsonPropertyName("session_id")]  string SessionId,
    [property: JsonPropertyName("device_name")] string DeviceName,
    [property: JsonPropertyName("local_dir")]   string LocalDir,
    [property: JsonPropertyName("remote_dir")]  string RemoteDir)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.OpenSession;
}

internal sealed record ListEntry(
    [property: JsonPropertyName("name")]     string Name,
    [property: JsonPropertyName("size")]     long Size,
    [property: JsonPropertyName("dir")]      bool Dir,
    [property: JsonPropertyName("modified")] string? Modified,
    [property: JsonPropertyName("perms")]    string? Perms,
    [property: JsonPropertyName("owner")]    string? Owner);

internal sealed record ListResultFrame(
    [property: JsonPropertyName("id")]      int Id,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("error")]   string? Error,
    [property: JsonPropertyName("path")]    string Path,
    [property: JsonPropertyName("entries")] IReadOnlyList<ListEntry> Entries)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.ListResult;
}

internal sealed record ResultFrame(
    [property: JsonPropertyName("id")]      int Id,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("error")]   string? Error)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.Result;
}

internal sealed record TransferProgressFrame(
    [property: JsonPropertyName("id")]         int Id,
    [property: JsonPropertyName("bytes")]      long Bytes,
    [property: JsonPropertyName("total_size")] long TotalSize)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.TransferProgress;
}

internal sealed record TransferDoneFrame(
    [property: JsonPropertyName("id")]      int Id,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("error")]   string? Error)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.TransferDone;
}

internal sealed record FileExistsFrame(
    [property: JsonPropertyName("id")]          int Id,
    [property: JsonPropertyName("session_id")]  string SessionId,
    [property: JsonPropertyName("download")]    bool Download,
    [property: JsonPropertyName("local_path")]  string LocalPath,
    [property: JsonPropertyName("local_size")]  long LocalSize,
    [property: JsonPropertyName("local_time")]  string? LocalTime,
    [property: JsonPropertyName("remote_name")] string RemoteName,
    [property: JsonPropertyName("remote_size")] long RemoteSize,
    [property: JsonPropertyName("remote_time")] string? RemoteTime,
    [property: JsonPropertyName("can_resume")]  bool CanResume)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.FileExists;
}

internal sealed record LogFrame(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("level")]      string Level,
    [property: JsonPropertyName("text")]       string Text)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.Log;
}

// Unsolicited notification — emitted when TheConnector mutates remote state
// outside an explicit FZ command (e.g. the implicit parent-dir mkdir inside
// an upload). Carries the deepest directory whose contents changed; FZ walks
// ancestors and debounces re-lists on its side. No id, no reply expected.
internal sealed record RemoteStateChangedFrame(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("path")]       string Path)
{
    [JsonPropertyName("msg")]
    [JsonPropertyOrder(-1)]
    public string Msg => IpcMsg.RemoteStateChanged;
}
