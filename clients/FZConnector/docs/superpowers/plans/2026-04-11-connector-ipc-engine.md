# Connector IPC Engine — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace FileZilla's FTP/SFTP engine with a named-pipe IPC client that receives all commands from The Connector C# app, making FileZilla a pure UI companion.

**Architecture:** A new `CConnectorControlSocket` plugs into FileZilla's existing engine framework at the protocol level (same slot as FTP/SFTP). It translates UI commands (list, transfer, delete, etc.) into JSON messages sent over a Windows named pipe to The Connector, and translates JSON responses back into FileZilla notifications. The pipe name arrives via `--ipc-pipe` command-line argument. The Connector (C# side) creates the pipe server and launches FileZilla as a child process.

**Tech Stack:** C++17, Win32 Named Pipes (message mode), nlohmann/json (MSYS2 package), wxWidgets event system for thread marshaling.

---

## File Structure

### New Files

| File | Responsibility |
|------|---------------|
| `src/engine/connector/pipe_client.h` | Named pipe I/O — connect, read/write JSON, dedicated reader thread |
| `src/engine/connector/pipe_client.cpp` | Implementation |
| `src/engine/connector/connector_socket.h` | `CConnectorControlSocket` — translates engine commands to pipe JSON |
| `src/engine/connector/connector_socket.cpp` | Implementation — Connect, List, FileTransfer, Delete, Mkdir, Rename, Rmdir, Chmod |
| `src/engine/connector/protocol.h` | Message type constants and JSON builder/parser helpers |

### Modified Files

| File | Change |
|------|--------|
| `src/include/server.h` | Add `CONNECTOR` to `ServerProtocol` enum |
| `src/engine/engineprivate.cpp` | Add `case CONNECTOR:` in `ContinueConnect()` to create `CConnectorControlSocket` |
| `src/engine/server.cpp` | Register protocol name "Connector" for the new enum value |
| `src/interface/cmdline.h` | Add `ipc_pipe` option enum |
| `src/interface/cmdline.cpp` | Parse `--ipc-pipe=<name>` argument |
| `src/interface/FileZilla.cpp` | Store pipe name globally, auto-connect on startup |
| `src/engine/Makefile.am` | Add new connector source files to build |

---

## Protocol Specification (what The Connector C# side must implement)

### Transport

- Windows Named Pipe in **message mode** (`PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE`)
- Pipe name format: `\\.\pipe\TheConnector_FZ_<guid>`
- The Connector creates the pipe server (`NamedPipeServerStream` with `PipeDirection.InOut`, `PipeTransmissionMode.Message`)
- The Connector launches `filezilla.exe --ipc-pipe=\\.\pipe\TheConnector_FZ_<guid>`
- FileZilla connects as a client via `CreateFile`
- Each `WriteFile`/`ReadFile` is one complete JSON message (kernel preserves boundaries)

### Message Format

Every message is a JSON object with a `"msg"` field identifying the type. Request/response pairs use an `"id"` field (integer) for correlation. The Connector can push events at any time (no `id` required for push events).

### Handshake

FileZilla sends immediately after connecting:
```json
{"msg":"hello","version":1}
```

The Connector responds:
```json
{"msg":"welcome","version":1}
```

### Session Management (Connector → FileZilla)

Open a session (FileZilla creates a tab and sets local directory):
```json
{
  "msg": "open_session",
  "session_id": "abc123",
  "device_name": "DEVICE-001",
  "local_dir": "C:\\FTP\\DEVICE-001\\2026-04-11",
  "remote_dir": "/"
}
```

FileZilla acknowledges:
```json
{"msg": "session_ack", "session_id": "abc123"}
```

Close a session:
```json
{"msg": "close_session", "session_id": "abc123"}
```

Connection state change:
```json
{"msg": "session_state", "session_id": "abc123", "state": "connected"}
{"msg": "session_state", "session_id": "abc123", "state": "disconnected", "error": "SSH connection lost"}
```

### Directory Listing (FileZilla → Connector → FileZilla)

Request:
```json
{"msg": "list", "id": 1, "session_id": "abc123", "path": "/remote/path"}
```

Response:
```json
{
  "msg": "list_result", "id": 1, "success": true,
  "path": "/remote/path",
  "entries": [
    {"name": "file.txt", "size": 1234, "dir": false, "modified": "2026-04-10T12:00:00Z", "perms": "-rwxr-xr-x", "owner": "user group"},
    {"name": "subdir", "size": 0, "dir": true, "modified": "2026-04-10T12:00:00Z", "perms": "drwxr-xr-x", "owner": "user group"}
  ]
}
```

Error response:
```json
{"msg": "list_result", "id": 1, "success": false, "error": "Permission denied"}
```

### File Transfer (FileZilla → Connector → FileZilla)

Download request:
```json
{
  "msg": "download", "id": 7, "session_id": "abc123",
  "remote_path": "/remote/dir/file.txt",
  "local_path": "C:\\local\\file.txt",
  "size": 1234567
}
```

Upload request:
```json
{
  "msg": "upload", "id": 8, "session_id": "abc123",
  "local_path": "C:\\local\\file.txt",
  "remote_path": "/remote/dir/file.txt",
  "size": 1234567
}
```

Progress (Connector pushes periodically):
```json
{"msg": "transfer_progress", "id": 7, "bytes": 500000, "total": 1234567}
```

Complete:
```json
{"msg": "transfer_done", "id": 7, "success": true}
{"msg": "transfer_done", "id": 8, "success": false, "error": "Disk full"}
```

### File Operations (FileZilla → Connector → FileZilla)

Delete files:
```json
{"msg": "delete", "id": 10, "session_id": "abc123", "path": "/remote/dir", "files": ["file1.txt", "file2.txt"]}
```

Remove directory:
```json
{"msg": "rmdir", "id": 11, "session_id": "abc123", "path": "/remote/parent", "dir": "subdir"}
```

Create directory:
```json
{"msg": "mkdir", "id": 12, "session_id": "abc123", "path": "/remote/newdir"}
```

Rename:
```json
{"msg": "rename", "id": 13, "session_id": "abc123", "from_path": "/remote/dir", "from_name": "old.txt", "to_path": "/remote/dir", "to_name": "new.txt"}
```

Change permissions:
```json
{"msg": "chmod", "id": 14, "session_id": "abc123", "path": "/remote/dir", "file": "script.sh", "perms": "755"}
```

Response for all operations:
```json
{"msg": "result", "id": 10, "success": true}
{"msg": "result", "id": 11, "success": false, "error": "Directory not empty"}
```

### Log Messages (Connector → FileZilla)

```json
{"msg": "log", "session_id": "abc123", "level": "status", "text": "Connected to DEVICE-001 via SSH"}
{"msg": "log", "session_id": "abc123", "level": "error", "text": "Transfer failed: connection reset"}
```

Levels: `"status"`, `"error"`, `"command"`, `"reply"`

---

## Tasks

### Task 1: Install nlohmann/json and add CONNECTOR protocol enum

**Files:**
- Modify: `src/include/server.h:58` — add enum value
- Modify: `src/engine/server.cpp` — register protocol name

- [ ] **Step 1: Install nlohmann/json**

```bash
C:/msys64/usr/bin/bash.exe --login -c "pacman -S --noconfirm mingw-w64-x86_64-nlohmann-json"
```

- [ ] **Step 2: Add CONNECTOR to ServerProtocol enum**

In `src/include/server.h`, before the `MAX_VALUE` line:

```cpp
	CLOUDFLARE_R2,

	CONNECTOR,

	MAX_VALUE = CONNECTOR
```

- [ ] **Step 3: Register protocol name in server.cpp**

Find the `GetProtocolName` function in `src/engine/server.cpp` and add a case:

```cpp
case CONNECTOR:
    return L"Connector";
```

Also in `GetProtocolFromName`:
```cpp
if (name == L"Connector") return CONNECTOR;
```

And in `GetDefaultPort`:
```cpp
case CONNECTOR:
    return 0;
```

And in `GetProtocolInfo` (the info table), add an entry for CONNECTOR.

- [ ] **Step 4: Commit**

```bash
git add -A && git commit -m "feat: add CONNECTOR protocol enum value"
```

---

### Task 2: Create the pipe client

**Files:**
- Create: `src/engine/connector/pipe_client.h`
- Create: `src/engine/connector/pipe_client.cpp`

- [ ] **Step 1: Create directory**

```bash
mkdir -p /c/filezillabuild/src/engine/connector
```

- [ ] **Step 2: Write pipe_client.h**

```cpp
#ifndef FILEZILLA_ENGINE_CONNECTOR_PIPE_CLIENT_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_PIPE_CLIENT_HEADER

#include <windows.h>
#include <nlohmann/json.hpp>

#include <string>
#include <functional>
#include <thread>
#include <mutex>
#include <atomic>
#include <deque>

using json = nlohmann::json;

class ConnectorPipeClient final
{
public:
    ConnectorPipeClient();
    ~ConnectorPipeClient();

    ConnectorPipeClient(ConnectorPipeClient const&) = delete;
    ConnectorPipeClient& operator=(ConnectorPipeClient const&) = delete;

    // Connect to the named pipe. Returns true on success.
    bool Connect(std::wstring const& pipe_name);

    // Disconnect and stop the reader thread.
    void Disconnect();

    bool IsConnected() const { return connected_.load(); }

    // Send a JSON message. Thread-safe.
    bool Send(json const& msg);

    // Set callback for incoming messages. Called on the reader thread.
    // The callback should be lightweight — post to the UI thread.
    void SetMessageCallback(std::function<void(json)> cb);

    // Set callback for pipe errors/disconnect. Called on the reader thread.
    void SetDisconnectCallback(std::function<void()> cb);

    // Generate a unique request ID.
    int NextRequestId() { return next_id_++; }

private:
    void ReaderThread();

    HANDLE pipe_{INVALID_HANDLE_VALUE};
    std::atomic<bool> connected_{false};
    std::atomic<bool> shutdown_{false};
    std::thread reader_thread_;
    std::mutex write_mutex_;
    std::atomic<int> next_id_{1};

    std::function<void(json)> message_cb_;
    std::function<void()> disconnect_cb_;
};

// Global pipe client singleton — set during app init from --ipc-pipe arg
ConnectorPipeClient& GetConnectorPipe();

// Global pipe name — empty if not in connector mode
std::wstring const& GetConnectorPipeName();
void SetConnectorPipeName(std::wstring const& name);

#endif
```

- [ ] **Step 3: Write pipe_client.cpp**

```cpp
#include "pipe_client.h"
#include <cassert>

namespace {
ConnectorPipeClient g_pipe;
std::wstring g_pipe_name;
}

ConnectorPipeClient& GetConnectorPipe() { return g_pipe; }
std::wstring const& GetConnectorPipeName() { return g_pipe_name; }
void SetConnectorPipeName(std::wstring const& name) { g_pipe_name = name; }

ConnectorPipeClient::ConnectorPipeClient() = default;

ConnectorPipeClient::~ConnectorPipeClient()
{
    Disconnect();
}

bool ConnectorPipeClient::Connect(std::wstring const& pipe_name)
{
    if (connected_) {
        return true;
    }

    pipe_ = CreateFileW(
        pipe_name.c_str(),
        GENERIC_READ | GENERIC_WRITE,
        0, nullptr,
        OPEN_EXISTING,
        0, nullptr
    );

    if (pipe_ == INVALID_HANDLE_VALUE) {
        return false;
    }

    // Set to message-read mode
    DWORD mode = PIPE_READMODE_MESSAGE;
    if (!SetNamedPipeHandleState(pipe_, &mode, nullptr, nullptr)) {
        CloseHandle(pipe_);
        pipe_ = INVALID_HANDLE_VALUE;
        return false;
    }

    shutdown_ = false;
    connected_ = true;

    // Send hello
    json hello;
    hello["msg"] = "hello";
    hello["version"] = 1;
    if (!Send(hello)) {
        CloseHandle(pipe_);
        pipe_ = INVALID_HANDLE_VALUE;
        connected_ = false;
        return false;
    }

    // Start reader thread
    reader_thread_ = std::thread(&ConnectorPipeClient::ReaderThread, this);

    return true;
}

void ConnectorPipeClient::Disconnect()
{
    shutdown_ = true;
    connected_ = false;

    if (pipe_ != INVALID_HANDLE_VALUE) {
        CancelIoEx(pipe_, nullptr);
        CloseHandle(pipe_);
        pipe_ = INVALID_HANDLE_VALUE;
    }

    if (reader_thread_.joinable()) {
        reader_thread_.join();
    }
}

bool ConnectorPipeClient::Send(json const& msg)
{
    if (!connected_ || pipe_ == INVALID_HANDLE_VALUE) {
        return false;
    }

    std::string data = msg.dump();
    std::lock_guard<std::mutex> lock(write_mutex_);

    DWORD written = 0;
    BOOL ok = WriteFile(pipe_, data.c_str(), static_cast<DWORD>(data.size()), &written, nullptr);
    return ok && written == data.size();
}

void ConnectorPipeClient::SetMessageCallback(std::function<void(json)> cb)
{
    message_cb_ = std::move(cb);
}

void ConnectorPipeClient::SetDisconnectCallback(std::function<void()> cb)
{
    disconnect_cb_ = std::move(cb);
}

void ConnectorPipeClient::ReaderThread()
{
    std::vector<char> buffer(65536);

    while (!shutdown_) {
        DWORD bytes_read = 0;
        BOOL ok = ReadFile(pipe_, buffer.data(), static_cast<DWORD>(buffer.size()), &bytes_read, nullptr);

        if (!ok || bytes_read == 0) {
            if (!shutdown_) {
                connected_ = false;
                if (disconnect_cb_) {
                    disconnect_cb_();
                }
            }
            break;
        }

        try {
            json msg = json::parse(std::string(buffer.data(), bytes_read));
            if (message_cb_) {
                message_cb_(std::move(msg));
            }
        }
        catch (json::parse_error const&) {
            // Malformed message — skip
        }
    }
}
```

- [ ] **Step 4: Commit**

```bash
git add -A && git commit -m "feat: add named pipe client for Connector IPC"
```

---

### Task 3: Create the protocol helpers

**Files:**
- Create: `src/engine/connector/protocol.h`

- [ ] **Step 1: Write protocol.h**

```cpp
#ifndef FILEZILLA_ENGINE_CONNECTOR_PROTOCOL_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_PROTOCOL_HEADER

#include <nlohmann/json.hpp>
#include <string>
#include <vector>

using json = nlohmann::json;

namespace connector_proto {

// Message types sent by FileZilla
constexpr const char* MSG_HELLO = "hello";
constexpr const char* MSG_SESSION_ACK = "session_ack";
constexpr const char* MSG_LIST = "list";
constexpr const char* MSG_DOWNLOAD = "download";
constexpr const char* MSG_UPLOAD = "upload";
constexpr const char* MSG_DELETE = "delete";
constexpr const char* MSG_RMDIR = "rmdir";
constexpr const char* MSG_MKDIR = "mkdir";
constexpr const char* MSG_RENAME = "rename";
constexpr const char* MSG_CHMOD = "chmod";

// Message types sent by The Connector
constexpr const char* MSG_WELCOME = "welcome";
constexpr const char* MSG_OPEN_SESSION = "open_session";
constexpr const char* MSG_CLOSE_SESSION = "close_session";
constexpr const char* MSG_SESSION_STATE = "session_state";
constexpr const char* MSG_LIST_RESULT = "list_result";
constexpr const char* MSG_RESULT = "result";
constexpr const char* MSG_TRANSFER_PROGRESS = "transfer_progress";
constexpr const char* MSG_TRANSFER_DONE = "transfer_done";
constexpr const char* MSG_LOG = "log";

inline std::string get_msg_type(json const& msg)
{
    return msg.value("msg", "");
}

inline int get_id(json const& msg)
{
    return msg.value("id", 0);
}

inline std::string get_session_id(json const& msg)
{
    return msg.value("session_id", "");
}

inline bool get_success(json const& msg)
{
    return msg.value("success", false);
}

inline std::string get_error(json const& msg)
{
    return msg.value("error", "");
}

} // namespace connector_proto

#endif
```

- [ ] **Step 2: Commit**

```bash
git add -A && git commit -m "feat: add IPC protocol message constants"
```

---

### Task 4: Create CConnectorControlSocket

**Files:**
- Create: `src/engine/connector/connector_socket.h`
- Create: `src/engine/connector/connector_socket.cpp`

- [ ] **Step 1: Write connector_socket.h**

```cpp
#ifndef FILEZILLA_ENGINE_CONNECTOR_SOCKET_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_SOCKET_HEADER

#include "../controlsocket.h"
#include "pipe_client.h"
#include "protocol.h"

#include <nlohmann/json.hpp>
#include <map>
#include <mutex>
#include <condition_variable>

using json = nlohmann::json;

class CConnectorControlSocket final : public CControlSocket
{
public:
    CConnectorControlSocket(CFileZillaEnginePrivate& engine);
    virtual ~CConnectorControlSocket();

    // CControlSocket interface
    virtual void Connect(CServer const& server, Credentials const& credentials) override;
    virtual void List(CServerPath const& path, std::wstring const& subDir, int flags) override;
    virtual void FileTransfer(CFileTransferCommand const& cmd) override;
    virtual void RawCommand(std::wstring const& command) override;
    virtual void Delete(CServerPath const& path, std::vector<std::wstring>&& files) override;
    virtual void RemoveDir(CServerPath const& path, std::wstring const& subDir) override;
    virtual void Mkdir(CServerPath const& path, transfer_flags const& flags) override;
    virtual void Rename(CRenameCommand const& command) override;
    virtual void Chmod(CChmodCommand const& command) override;
    virtual int Disconnect() override;

protected:
    virtual bool SetAsyncRequestReply(CAsyncRequestNotification* pNotification) override;
    virtual void operator()(fz::event_base const& ev) override;

private:
    // Handle a message from the pipe (called on UI thread via event)
    void OnPipeMessage(json const& msg);
    void OnPipeDisconnect();

    // Process specific message types
    void HandleListResult(json const& msg);
    void HandleResult(json const& msg);
    void HandleTransferProgress(json const& msg);
    void HandleTransferDone(json const& msg);
    void HandleOpenSession(json const& msg);
    void HandleSessionState(json const& msg);
    void HandleLog(json const& msg);

    // Build a CDirectoryListing from JSON entries
    CDirectoryListing BuildListing(CServerPath const& path, json const& entries);

    // Convert wstring path to UTF-8 for JSON
    static std::string ToUtf8(std::wstring const& s);
    static std::wstring FromUtf8(std::string const& s);

    std::string session_id_;

    // Track pending requests by ID
    struct PendingRequest {
        Command command_type;
        CServerPath path;
        std::wstring subdir;
        int flags{};
    };
    std::map<int, PendingRequest> pending_requests_;
};

// Custom event for pipe messages arriving on the UI thread
struct ConnectorPipeMessageEvent;
typedef fz::simple_event<ConnectorPipeMessageEvent, std::string> CConnectorPipeEvent;

struct ConnectorPipeDisconnectEvent;
typedef fz::simple_event<ConnectorPipeDisconnectEvent> CConnectorPipeDisconnectEvent;

#endif
```

- [ ] **Step 2: Write connector_socket.cpp**

```cpp
#include "../filezilla.h"
#include "connector_socket.h"
#include "../engineprivate.h"

#include <libfilezilla/local_filesys.hpp>
#include <libfilezilla/util.hpp>

CConnectorControlSocket::CConnectorControlSocket(CFileZillaEnginePrivate& engine)
    : CControlSocket(engine)
{
    auto& pipe = GetConnectorPipe();

    // Route incoming pipe messages to our event handler on the engine thread
    pipe.SetMessageCallback([this](json msg) {
        std::string raw = msg.dump();
        send_event<CConnectorPipeEvent>(std::move(raw));
    });

    pipe.SetDisconnectCallback([this]() {
        send_event<CConnectorPipeDisconnectEvent>();
    });
}

CConnectorControlSocket::~CConnectorControlSocket()
{
    remove_handler();
    auto& pipe = GetConnectorPipe();
    pipe.SetMessageCallback(nullptr);
    pipe.SetDisconnectCallback(nullptr);
}

void CConnectorControlSocket::operator()(fz::event_base const& ev)
{
    if (fz::dispatch<CConnectorPipeEvent>(ev, this, &CConnectorControlSocket::OnPipeMessageRaw)) {
        return;
    }
    if (fz::dispatch<CConnectorPipeDisconnectEvent>(ev, this, &CConnectorControlSocket::OnPipeDisconnect)) {
        return;
    }
    CControlSocket::operator()(ev);
}

// This is called on the engine event loop thread
void CConnectorControlSocket::OnPipeMessageRaw(std::string const& raw)
{
    try {
        json msg = json::parse(raw);
        OnPipeMessage(msg);
    }
    catch (json::parse_error const&) {
        log(logmsg::error, L"Connector: malformed JSON from pipe");
    }
}

void CConnectorControlSocket::OnPipeMessage(json const& msg)
{
    std::string type = connector_proto::get_msg_type(msg);

    if (type == connector_proto::MSG_WELCOME) {
        // Handshake complete, nothing to do
    }
    else if (type == connector_proto::MSG_LIST_RESULT) {
        HandleListResult(msg);
    }
    else if (type == connector_proto::MSG_RESULT) {
        HandleResult(msg);
    }
    else if (type == connector_proto::MSG_TRANSFER_PROGRESS) {
        HandleTransferProgress(msg);
    }
    else if (type == connector_proto::MSG_TRANSFER_DONE) {
        HandleTransferDone(msg);
    }
    else if (type == connector_proto::MSG_OPEN_SESSION) {
        HandleOpenSession(msg);
    }
    else if (type == connector_proto::MSG_SESSION_STATE) {
        HandleSessionState(msg);
    }
    else if (type == connector_proto::MSG_LOG) {
        HandleLog(msg);
    }
}

void CConnectorControlSocket::OnPipeDisconnect()
{
    log(logmsg::error, L"Connector: pipe disconnected");
    DoClose(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
}

// === Command implementations ===

void CConnectorControlSocket::Connect(CServer const& server, Credentials const& credentials)
{
    currentServer_ = server;
    credentials_ = credentials;

    auto& pipe = GetConnectorPipe();
    if (!pipe.IsConnected()) {
        if (!pipe.Connect(GetConnectorPipeName())) {
            log(logmsg::error, L"Connector: failed to connect to pipe");
            ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
            return;
        }
    }

    // For the connector protocol, we're "connected" as soon as the pipe is up.
    // The actual device connection is managed by The Connector.
    log(logmsg::status, L"Connected to The Connector");
    ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::List(CServerPath const& path, std::wstring const& subDir, int flags)
{
    CServerPath resolved_path = path;
    if (!subDir.empty()) {
        if (!resolved_path.AddSegment(subDir)) {
            log(logmsg::error, L"Connector: invalid path");
            ResetOperation(FZ_REPLY_ERROR);
            return;
        }
    }

    if (resolved_path.empty()) {
        resolved_path = currentPath_;
        if (resolved_path.empty()) {
            resolved_path.SetType(DEFAULT);
            resolved_path = CServerPath(L"/");
        }
    }

    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    json req;
    req["msg"] = connector_proto::MSG_LIST;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["path"] = ToUtf8(resolved_path.GetPath());

    PendingRequest pr;
    pr.command_type = Command::list;
    pr.path = resolved_path;
    pr.flags = flags;
    pending_requests_[id] = pr;

    if (!pipe.Send(req)) {
        pending_requests_.erase(id);
        log(logmsg::error, L"Connector: failed to send list request");
        ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
        return;
    }

    log(logmsg::status, L"Listing directory %s", resolved_path.GetPath());
}

void CConnectorControlSocket::FileTransfer(CFileTransferCommand const& cmd)
{
    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    bool download = (cmd.GetFlags() & transfer_flags::download) != 0;

    json req;
    req["msg"] = download ? connector_proto::MSG_DOWNLOAD : connector_proto::MSG_UPLOAD;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["remote_path"] = ToUtf8(cmd.GetRemotePath().FormatFilename(cmd.GetRemoteFile()));

    if (download) {
        req["local_path"] = ToUtf8(cmd.GetWriter().name());
    }
    else {
        req["local_path"] = ToUtf8(cmd.GetReader().name());
    }

    PendingRequest pr;
    pr.command_type = Command::transfer;
    pending_requests_[id] = pr;

    // Init transfer status
    engine_.transfer_status_.Init(-1, 0, false);
    engine_.transfer_status_.SetStartTime();

    if (!pipe.Send(req)) {
        pending_requests_.erase(id);
        ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
        return;
    }

    log(logmsg::status, L"%s %s", download ? L"Downloading" : L"Uploading",
        cmd.GetRemoteFile());
}

void CConnectorControlSocket::Delete(CServerPath const& path, std::vector<std::wstring>&& files)
{
    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    json file_array = json::array();
    for (auto const& f : files) {
        file_array.push_back(ToUtf8(f));
    }

    json req;
    req["msg"] = connector_proto::MSG_DELETE;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["path"] = ToUtf8(path.GetPath());
    req["files"] = file_array;

    PendingRequest pr;
    pr.command_type = Command::del;
    pr.path = path;
    pending_requests_[id] = pr;

    pipe.Send(req);
    log(logmsg::status, L"Deleting %zu file(s)", files.size());
}

void CConnectorControlSocket::RemoveDir(CServerPath const& path, std::wstring const& subDir)
{
    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    json req;
    req["msg"] = connector_proto::MSG_RMDIR;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["path"] = ToUtf8(path.GetPath());
    req["dir"] = ToUtf8(subDir);

    PendingRequest pr;
    pr.command_type = Command::removedir;
    pr.path = path;
    pr.subdir = subDir;
    pending_requests_[id] = pr;

    pipe.Send(req);
}

void CConnectorControlSocket::Mkdir(CServerPath const& path, transfer_flags const&)
{
    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    json req;
    req["msg"] = connector_proto::MSG_MKDIR;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["path"] = ToUtf8(path.GetPath());

    PendingRequest pr;
    pr.command_type = Command::mkdir;
    pr.path = path;
    pending_requests_[id] = pr;

    pipe.Send(req);
}

void CConnectorControlSocket::Rename(CRenameCommand const& cmd)
{
    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    json req;
    req["msg"] = connector_proto::MSG_RENAME;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["from_path"] = ToUtf8(cmd.GetFromPath().GetPath());
    req["from_name"] = ToUtf8(cmd.GetFromFile());
    req["to_path"] = ToUtf8(cmd.GetToPath().GetPath());
    req["to_name"] = ToUtf8(cmd.GetToFile());

    PendingRequest pr;
    pr.command_type = Command::rename;
    pending_requests_[id] = pr;

    pipe.Send(req);
}

void CConnectorControlSocket::Chmod(CChmodCommand const& cmd)
{
    auto& pipe = GetConnectorPipe();
    int id = pipe.NextRequestId();

    json req;
    req["msg"] = connector_proto::MSG_CHMOD;
    req["id"] = id;
    req["session_id"] = session_id_;
    req["path"] = ToUtf8(cmd.GetPath().GetPath());
    req["file"] = ToUtf8(cmd.GetFile());
    req["perms"] = ToUtf8(cmd.GetPermission());

    PendingRequest pr;
    pr.command_type = Command::chmod;
    pending_requests_[id] = pr;

    pipe.Send(req);
}

void CConnectorControlSocket::RawCommand(std::wstring const&)
{
    ResetOperation(FZ_REPLY_NOTSUPPORTED);
}

int CConnectorControlSocket::Disconnect()
{
    log(logmsg::status, L"Disconnected from The Connector");
    return DoClose();
}

bool CConnectorControlSocket::SetAsyncRequestReply(CAsyncRequestNotification*)
{
    return true;
}

// === Response handlers ===

void CConnectorControlSocket::HandleListResult(json const& msg)
{
    int id = connector_proto::get_id(msg);
    auto it = pending_requests_.find(id);
    if (it == pending_requests_.end()) return;

    auto pr = it->second;
    pending_requests_.erase(it);

    if (!connector_proto::get_success(msg)) {
        log(logmsg::error, L"Listing failed: %s", FromUtf8(connector_proto::get_error(msg)));
        ResetOperation(FZ_REPLY_ERROR);
        return;
    }

    CServerPath path(FromUtf8(msg.value("path", "")));
    CDirectoryListing listing = BuildListing(path, msg["entries"]);

    engine_.GetDirectoryCache().Store(listing, currentServer_);
    currentPath_ = path;
    SendDirectoryListingNotification(path, false);
    ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::HandleResult(json const& msg)
{
    int id = connector_proto::get_id(msg);
    auto it = pending_requests_.find(id);
    if (it == pending_requests_.end()) return;

    auto pr = it->second;
    pending_requests_.erase(it);

    if (!connector_proto::get_success(msg)) {
        log(logmsg::error, L"Operation failed: %s", FromUtf8(connector_proto::get_error(msg)));
        ResetOperation(FZ_REPLY_ERROR);
        return;
    }

    // Invalidate directory cache for the affected path
    if (!pr.path.empty()) {
        engine_.GetDirectoryCache().InvalidateServer(currentServer_);
    }

    ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::HandleTransferProgress(json const& msg)
{
    int64_t bytes = msg.value("bytes", int64_t(0));
    int64_t total = msg.value("total", int64_t(-1));

    engine_.transfer_status_.Update(bytes);
}

void CConnectorControlSocket::HandleTransferDone(json const& msg)
{
    int id = connector_proto::get_id(msg);
    auto it = pending_requests_.find(id);
    if (it != pending_requests_.end()) {
        pending_requests_.erase(it);
    }

    engine_.transfer_status_.Reset();

    if (!connector_proto::get_success(msg)) {
        log(logmsg::error, L"Transfer failed: %s", FromUtf8(connector_proto::get_error(msg)));
        ResetOperation(FZ_REPLY_ERROR);
        return;
    }

    log(logmsg::status, L"Transfer complete");
    ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::HandleOpenSession(json const& msg)
{
    session_id_ = msg.value("session_id", "");
    std::string device = msg.value("device_name", "");
    log(logmsg::status, L"Session opened for device: %s", FromUtf8(device));

    // Send acknowledgment
    json ack;
    ack["msg"] = connector_proto::MSG_SESSION_ACK;
    ack["session_id"] = session_id_;
    GetConnectorPipe().Send(ack);
}

void CConnectorControlSocket::HandleSessionState(json const& msg)
{
    std::string state = msg.value("state", "");
    if (state == "disconnected") {
        std::string error = msg.value("error", "Connection lost");
        log(logmsg::error, L"Device disconnected: %s", FromUtf8(error));
        DoClose(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
    }
}

void CConnectorControlSocket::HandleLog(json const& msg)
{
    std::string level_str = msg.value("level", "status");
    std::string text = msg.value("text", "");

    logmsg::type level = logmsg::status;
    if (level_str == "error") level = logmsg::error;
    else if (level_str == "command") level = logmsg::command;
    else if (level_str == "reply") level = logmsg::reply;

    log(level, L"%s", FromUtf8(text));
}

// === Helpers ===

CDirectoryListing CConnectorControlSocket::BuildListing(CServerPath const& path, json const& entries)
{
    CDirectoryListing listing;
    listing.path = path;
    listing.m_firstListTime = fz::datetime::now();

    size_t count = entries.size();
    listing.resize(count);

    for (size_t i = 0; i < count; ++i) {
        auto const& e = entries[i];
        CDirentry& entry = listing[i];

        entry.name = FromUtf8(e.value("name", ""));
        entry.size = e.value("size", int64_t(-1));
        entry.flags = 0;
        if (e.value("dir", false)) {
            entry.flags |= CDirentry::flag_dir;
        }

        std::string mod = e.value("modified", "");
        if (!mod.empty()) {
            entry.time.set(fz::to_wstring_from_utf8(mod), fz::datetime::utc);
        }

        std::string perms = e.value("perms", "");
        if (!perms.empty()) {
            entry.permissions = fz::to_wstring_from_utf8(perms);
            listing.m_flags |= CDirectoryListing::listing_has_perms;
        }

        std::string owner = e.value("owner", "");
        if (!owner.empty()) {
            entry.ownerGroup = fz::to_wstring_from_utf8(owner);
            listing.m_flags |= CDirectoryListing::listing_has_usergroup;
        }
    }

    return listing;
}

std::string CConnectorControlSocket::ToUtf8(std::wstring const& s)
{
    return fz::to_utf8(s);
}

std::wstring CConnectorControlSocket::FromUtf8(std::string const& s)
{
    return fz::to_wstring_from_utf8(s);
}
```

- [ ] **Step 3: Commit**

```bash
git add -A && git commit -m "feat: add CConnectorControlSocket — IPC engine replacement"
```

---

### Task 5: Hook into the engine — protocol registration and socket creation

**Files:**
- Modify: `src/engine/engineprivate.cpp:535-563`
- Modify: `src/engine/server.cpp`

- [ ] **Step 1: Add CONNECTOR case to ContinueConnect in engineprivate.cpp**

After the STORJ case and before `default:`:

```cpp
#if ENABLE_STORJ
	case STORJ:
	case STORJ_GRANT:
		controlSocket_ = std::make_unique<CStorjControlSocket>(*this);
		break;
#endif
	case CONNECTOR:
		controlSocket_ = std::make_unique<CConnectorControlSocket>(*this);
		break;
	default:
```

Add the include at the top of engineprivate.cpp:
```cpp
#include "connector/connector_socket.h"
```

- [ ] **Step 2: Register protocol info in server.cpp**

Find the protocol info table and all switch statements that handle protocols. Add `CONNECTOR` entries to each. Key entries needed:

In `CServer::GetProtocolName`:
```cpp
case CONNECTOR: return L"Connector";
```

In `CServer::GetProtocolFromName`:
```cpp
if (name == L"Connector") return CONNECTOR;
```

In `CServer::GetDefaultPort`:
```cpp
case CONNECTOR: return 0;
```

In the `protocolInfos` table (if it exists), add:
```cpp
{CONNECTOR, L"Connector", false, false}
```

- [ ] **Step 3: Commit**

```bash
git add -A && git commit -m "feat: wire CConnectorControlSocket into engine protocol dispatch"
```

---

### Task 6: Add --ipc-pipe command-line argument

**Files:**
- Modify: `src/interface/cmdline.h`
- Modify: `src/interface/cmdline.cpp`
- Modify: `src/interface/FileZilla.cpp`

- [ ] **Step 1: Add ipc_pipe to cmdline.h**

Add to `t_option` enum:
```cpp
enum t_option
{
    logontype,
    site,
    local,
    ipc_pipe
};
```

- [ ] **Step 2: Add --ipc-pipe parser to cmdline.cpp**

In the constructor, add:
```cpp
m_parser.AddOption(_T(""), _T("ipc-pipe"), _("Connect to The Connector via named pipe"));
```

In `GetOption`, add a case:
```cpp
case ipc_pipe:
    if (m_parser.Found(_T("ipc-pipe"), &value)) {
        return value.ToStdWstring();
    }
    break;
```

- [ ] **Step 3: Store pipe name and auto-connect in FileZilla.cpp**

In `CFileZillaApp::OnInit` (or `ProcessCommandLine`), after command line parsing:

```cpp
// Check for Connector IPC mode
std::wstring pipe_name = m_pCommandLine->GetOption(CCommandLine::ipc_pipe);
if (!pipe_name.empty()) {
    SetConnectorPipeName(pipe_name);
}
```

Add at top of FileZilla.cpp:
```cpp
#include "../engine/connector/pipe_client.h"
```

Then in `CMainFrame` initialization (after engine context is created), if pipe name is set, auto-connect:

After the main frame is created and shown, if in connector mode, connect the pipe and wait for `open_session`:

```cpp
if (!GetConnectorPipeName().empty()) {
    auto& pipe = GetConnectorPipe();
    if (!pipe.Connect(GetConnectorPipeName())) {
        wxMessageBoxEx(L"Failed to connect to The Connector IPC pipe.", L"Error");
        return false;
    }
}
```

- [ ] **Step 4: Commit**

```bash
git add -A && git commit -m "feat: add --ipc-pipe command-line argument and auto-connect"
```

---

### Task 7: Update build system

**Files:**
- Modify: `src/engine/Makefile.am`

- [ ] **Step 1: Add connector source files to Makefile.am**

Add to `libfzclient_private_la_SOURCES`:
```makefile
		connector/pipe_client.cpp \
		connector/connector_socket.cpp \
```

Add to `noinst_HEADERS`:
```makefile
		connector/pipe_client.h \
		connector/connector_socket.h \
		connector/protocol.h \
```

Add nlohmann/json to CPPFLAGS (it is header-only and installed to `/mingw64/include`):
```makefile
libfzclient_private_la_CPPFLAGS += -I/mingw64/include
```

- [ ] **Step 2: Reconfigure and build**

```bash
C:/msys64/usr/bin/bash.exe --login -c "
export PATH='/mingw64/bin:/usr/bin:\$PATH'
cd /c/filezillabuild/compile
rm -rf *
CXXFLAGS='-I/c/filezillabuild/fzssh_stub' CPPFLAGS='-I/c/filezillabuild/fzssh_stub' ../configure --disable-sftp --disable-storj --disable-autoupdatecheck --disable-manualupdatecheck --disable-locales --disable-shellext --with-pugixml=builtin --with-wx-config=/mingw64/bin/wx-config-3.2 2>&1 | tail -5
make -j\$(nproc) 2>&1 | tail -20
"
```

- [ ] **Step 3: Fix any compilation errors**

Iterate on compile errors until the build succeeds. Common issues:
- Missing includes
- API mismatches (check CControlSocket method signatures match exactly)
- json library path issues
- Forward declaration needs

- [ ] **Step 4: Commit**

```bash
git add -A && git commit -m "feat: build system updated for Connector IPC engine"
```

---

### Task 8: Test with a minimal C# pipe server

This is a verification step — create a throwaway C# console app that acts as The Connector's pipe server to prove the round trip works.

- [ ] **Step 1: Create test pipe server (C# console app)**

```csharp
// Save as C:\filezillabuild\test_pipe_server\Program.cs
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

var pipeName = "TheConnector_FZ_test";
Console.WriteLine($"Pipe server: \\\\.\\pipe\\{pipeName}");

using var server = new NamedPipeServerStream(pipeName,
    PipeDirection.InOut, 1, PipeTransmissionMode.Message);

Console.WriteLine("Waiting for FileZilla...");
await server.WaitForConnectionAsync();
Console.WriteLine("Connected!");

// Read hello
var buffer = new byte[65536];
int read = await server.ReadAsync(buffer);
var hello = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, read));
Console.WriteLine($"Received: {hello.RootElement}");

// Send welcome
var welcome = JsonSerializer.SerializeToUtf8Bytes(new { msg = "welcome", version = 1 });
await server.WriteAsync(welcome);
Console.WriteLine("Sent welcome");

// Send open_session
await Task.Delay(500);
var session = JsonSerializer.SerializeToUtf8Bytes(new {
    msg = "open_session",
    session_id = "test1",
    device_name = "TEST-DEVICE",
    local_dir = @"C:\temp",
    remote_dir = "/"
});
await server.WriteAsync(session);
Console.WriteLine("Sent open_session");

// Wait for session_ack
read = await server.ReadAsync(buffer);
var ack = Encoding.UTF8.GetString(buffer, 0, read);
Console.WriteLine($"Received: {ack}");

// Wait for list request
Console.WriteLine("Waiting for list request...");
read = await server.ReadAsync(buffer);
var listReq = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, read));
Console.WriteLine($"Received: {listReq.RootElement}");
int reqId = listReq.RootElement.GetProperty("id").GetInt32();

// Send list response
var listResult = JsonSerializer.SerializeToUtf8Bytes(new {
    msg = "list_result", id = reqId, success = true,
    path = "/",
    entries = new[] {
        new { name = "documents", size = 0, dir = true, modified = "2026-04-10T12:00:00Z", perms = "drwxr-xr-x", owner = "user group" },
        new { name = "readme.txt", size = 1234, dir = false, modified = "2026-04-10T15:30:00Z", perms = "-rw-r--r--", owner = "user group" },
        new { name = "backup.tar.gz", size = 104857600, dir = false, modified = "2026-04-09T08:00:00Z", perms = "-rw-r--r--", owner = "user group" }
    }
});
await server.WriteAsync(listResult);
Console.WriteLine("Sent list_result with 3 entries");

Console.WriteLine("Press Enter to exit...");
Console.ReadLine();
```

- [ ] **Step 2: Run test**

Terminal 1 — Start the pipe server:
```bash
cd C:\filezillabuild\test_pipe_server
dotnet run
```

Terminal 2 — Launch FileZilla in connector mode:
```bash
C:/msys64/usr/bin/bash.exe --login -c "
export PATH='/mingw64/bin:/c/filezillabuild/compile/src/engine/.libs:/c/filezillabuild/compile/src/commonui/.libs:\$PATH'
export FZ_DATADIR='/c/filezillabuild/src/interface'
/c/filezillabuild/compile/src/interface/.libs/filezilla.exe --ipc-pipe='\\\\.\\pipe\\TheConnector_FZ_test'
"
```

Expected: FileZilla opens, connects to the pipe, receives the test file listing, and displays 3 entries (documents/, readme.txt, backup.tar.gz) in the remote pane.

- [ ] **Step 3: Commit**

```bash
git add -A && git commit -m "feat: complete Connector IPC engine — ready for integration"
```

---

## What The Connector Must Implement (C# Side)

### Summary

The Connector needs a new module: `ConnectorIpcServer` that:

1. Creates a `NamedPipeServerStream` with `PipeTransmissionMode.Message` and `PipeDirection.InOut`
2. Launches `filezilla.exe --ipc-pipe=\\.\pipe\<name>`
3. Handles the handshake (`hello` → `welcome`)
4. Sends `open_session` when a device connects
5. Listens for commands (`list`, `download`, `upload`, `delete`, `rmdir`, `mkdir`, `rename`, `chmod`)
6. Translates commands to `IFileTransfer` / `SshConnectionManager` calls
7. Sends responses (`list_result`, `result`, `transfer_progress`, `transfer_done`)
8. Sends `session_state` events when the SSH connection changes
9. Sends `log` messages for the FileZilla message log

The existing `FileBrowserForm`, `FileBrowserController`, `TransferQueue`, `IFileTransfer` implementations, `SftpFileTransfer`, and `FtpFileTransfer` can all be removed once this is working — the FileZilla UI replaces all of that functionality.
