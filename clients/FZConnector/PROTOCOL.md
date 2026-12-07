# FZConnector ↔ TheConnector IPC Protocol

**Protocol version:** 1
**Last reviewed:** 2026-08-15 against The Connector v7.3.2 and FZConnector v6.99.7
**Canonical references:**
- FZ-side message constants: `src/engine/connector/protocol.h`
- FZ-side send/parse: `src/engine/connector/connector_socket.cpp`
- FZ-side pipe client: `src/engine/connector/pipe_client.cpp`
- C#-side constants: `TheConnectorApp/Modules/Ipc/IpcProtocol.cs`
- C#-side DTOs: `TheConnectorApp/Modules/Ipc/IpcDtos.cs`

This document is the single source of truth for the wire protocol. If code
and doc disagree, update whichever is wrong in the **same PR** as the fix.

---

## Transport

- **Channel:** Windows named pipe, duplex, opened by TheConnector. FZConnector
  is the client; connects once at startup, disconnects on exit.
- **Framing:** one UTF-8 JSON document per Windows named-pipe **message**.
  Each sender performs one pipe write for one logical frame; each receiver
  reads until that message boundary. There is no newline delimiter, length
  prefix, or binary payload.
- **Maximum logical frame:** 64 MiB. Both receivers reject a message above
  this limit and resume at the next message boundary. Senders MUST reject an
  oversized serialized frame before beginning the pipe write.
- **Ordering:** FIFO per direction. No interleaving guarantees across
  directions.
- **Backpressure:** each process owns a writer queue. A queue-capacity wait may
  be cancellable, but the final native pipe write can remain blocked until the
  peer reads or the pipe is closed.

---

## Handshake

1. FZ connects the pipe. TheConnector sets `session_id` and prepares to serve.
2. FZ sends `hello { version: 1 }` as its first frame (sent unconditionally
   from `ConnectorPipeClient::Connect`).
3. TheConnector replies with `welcome` (and may follow with `open_session`,
   `log`, or `remote_state_changed` messages).
4. FZ on receiving `welcome` logs "handshake complete" (primary socket only).
5. On `open_session`, FZ replies with `session_ack { session_id }`.

If FZ does not receive `welcome` it does not block operations, but the UX
is undefined — TheConnector SHOULD send `welcome` before any other frame.

---

## Field conventions

- `msg` (string, **required**): message type discriminator. See tables below.
- `id` (int, **required** on request/reply messages): monotonic request
  identifier minted by `ConnectorPipeClient::NextRequestId()`. Starts at 1,
  atomically increments for the lifetime of the FZ process. Never reused
  across reconnect, never reset until FZ exits.
- `session_id` (string, **required** on per-session ops): opaque token
  TheConnector supplies in `open_session`. FZ echoes it on every per-session
  frame. Sessions are mutually distrustful — a frame with a stale
  `session_id` after a session rotation MUST NOT be honored.
- `success` (bool): `true` on successful completion, `false` otherwise.
- `error` (string, optional): human-readable failure reason. Surfaces to FZ's
  log pane unchanged.
- All path fields are UTF-8 strings. Remote paths use the remote server's
  separator convention (typically `/`). Local paths use host-native
  separators (`\` on Windows).

---

## FZ → Connector messages

### `hello` — protocol handshake
| field | type | notes |
|-|-|-|
| `msg` | string | `"hello"` |
| `version` | int | currently `1` |

Sent once, immediately after pipe connect. No `id`.

---

### `session_ack` — acknowledge new session
| field | type | notes |
|-|-|-|
| `msg` | string | `"session_ack"` |
| `session_id` | string | the id TheConnector just opened |

Sent in response to `open_session`. No `id`.

---

### `list` — directory listing
| field | type | notes |
|-|-|-|
| `msg` | string | `"list"` |
| `id` | int | request id |
| `session_id` | string | |
| `path` | string | remote directory, e.g. `/var/log` |

**Reply:** `list_result` with matching `id`.

---

### `download` / `upload` — file transfer
| field | type | notes |
|-|-|-|
| `msg` | string | `"download"` or `"upload"` |
| `id` | int | request id, also used for `transfer_progress`/`transfer_done`/`file_exists` correlation |
| `session_id` | string | |
| `remote_path` | string | full remote path including filename |
| `local_path` | string | full local path including filename |

**Replies:**
- zero or more `transfer_progress` frames (optional)
- optional `file_exists` frame (if a name collision needs user decision)
- exactly one `transfer_done` frame at the end, with matching `id`

The first `transfer_progress` frame MUST carry `total_size: int64`
(the full size of the file being transferred) so FZ can re-Init
`transfer_status_` with a real total and render a filled/green progress
bar. See `transfer_progress` below for the field definition.

---

### `delete` — delete files in a directory
| field | type | notes |
|-|-|-|
| `msg` | string | `"delete"` |
| `id` | int | |
| `session_id` | string | |
| `path` | string | directory containing the files |
| `files` | array of string | file names, not paths |

**Reply:** `result` with matching `id`.

On success, FZ invalidates the cache for `path` and re-lists it.

---

### `rmdir` — remove directory
| field | type | notes |
|-|-|-|
| `msg` | string | `"rmdir"` |
| `id` | int | |
| `session_id` | string | |
| `path` | string | parent directory |
| `dir` | string | subdirectory name |

**Reply:** `result` with matching `id`.

---

### `mkdir` — create directory
| field | type | notes |
|-|-|-|
| `msg` | string | `"mkdir"` |
| `id` | int | |
| `session_id` | string | |
| `path` | string | full path of the directory to create |

**Reply:** `result` with matching `id`.

TheConnector is responsible for creating parent directories recursively if
they do not exist. FZ issues a single `mkdir` per user action.

---

### `rename` — rename / move
| field | type | notes |
|-|-|-|
| `msg` | string | `"rename"` |
| `id` | int | |
| `session_id` | string | |
| `from_path` | string | source directory |
| `from_name` | string | source file/dir name |
| `to_path` | string | destination directory |
| `to_name` | string | destination file/dir name |

**Reply:** `result` with matching `id`.

---

### `chmod` — change permissions
| field | type | notes |
|-|-|-|
| `msg` | string | `"chmod"` |
| `id` | int | |
| `session_id` | string | |
| `path` | string | directory |
| `file` | string | file/dir name |
| `perms` | string | octal-ish permissions string, e.g. `"0644"` or `"rwxr-xr-x"`; TheConnector chooses the canonical form its SSH lib expects |

**Reply:** `result` with matching `id`.

---

### `file_exists_reply` — user decision on name collision
| field | type | notes |
|-|-|-|
| `msg` | string | `"file_exists_reply"` |
| `id` | int | the original **transfer** id (NOT the `file_exists` id — they are the same) |
| `action` | string | one of: `skip`, `overwrite`, `overwrite_newer`, `overwrite_size`, `overwrite_size_or_newer`, `resume`, `rename` |
| `new_name` | string | required only when `action == "rename"` |

See `IpcFileExistsAction` in `IpcProtocol.cs` for the action enumeration.
On `rename` without `new_name`, TheConnector SHOULD skip the file and log.

---

### `cancel` — abort an in-flight op
| field | type | notes |
|-|-|-|
| `msg` | string | `"cancel"` |
| `id` | int | the request id to cancel |
| `session_id` | string | |

Emitted per-id by `CConnectorControlSocket::Cancel()` for every entry in
`pending_requests_`. Notably:
- FZ never sends a single "cancel everything" frame. Each in-flight op gets
  its own cancel.
- Uncheck "Process Queue" in FZ → FZ calls Cancel on each active engine →
  each engine iterates its pending requests and sends one cancel each.
- If a cancel races the original op's reply, TheConnector MUST tolerate
  receiving `cancel` for an id that has already completed or was never
  registered — silently drop.
- If a cancel arrives for an id that was sent into the pipe but TheConnector
  never registered (write was queued but crashed before the reader picked
  it up), the cancel is a no-op on the C# side. The C# `_preCancelledIds`
  defensive set handles this case.

The current FZConnector never emits `queue_pause` or `queue_resume`. The
Connector still accepts these two legacy advisory inputs as no-ops so an
older sidecar cannot strand its reader, but they are not active protocol
messages and new senders MUST NOT emit them.

---

## Connector → FZ messages

### `welcome` — handshake ack
| field | type | notes |
|-|-|-|
| `msg` | string | `"welcome"` |
| (other fields) | | currently ignored by FZ |

Sent once after FZ's `hello`.

---

### `open_session` — device session available
| field | type | notes |
|-|-|-|
| `msg` | string | `"open_session"` |
| `session_id` | string | new or rotated session id |
| `device_name` | string | UI title name (e.g. `"N54810"` or `"CCS-N54810"`) |
| `local_dir` | string | initial local directory for the local pane |
| `remote_dir` | string | initial remote directory (defaults to `"/"` if omitted) |

FZ replies with `session_ack` once processed. Only the primary socket
updates the window title / fires `FireSessionOpened` — broadcasting to
multiple sockets would re-fire the UI callback once per concurrent engine.

---

### `session_state` — tolerated legacy session health input
| field | type | notes |
|-|-|-|
| `msg` | string | `"session_state"` |
| `state` | string | `"connected"` or `"disconnected"` |
| `error` | string | optional, used on `"disconnected"` |

The current Connector does not emit this message; it closes the owned sidecar
session/process during teardown or recovery instead. FZConnector continues to
accept the legacy frame for compatibility.

`"disconnected"` calls `DoClose(FZ_REPLY_ERROR \| FZ_REPLY_DISCONNECTED)`
on the control socket. The queue engine's retry machinery may then fire a
reconnect.

---

### `list_result` — directory listing response
| field | type | notes |
|-|-|-|
| `msg` | string | `"list_result"` |
| `id` | int | matches the `list` request |
| `success` | bool | |
| `error` | string | on failure |
| `path` | string | echoed |
| `entries` | array | list of entry objects (see below) |

**Entry object:**
| field | type | notes |
|-|-|-|
| `name` | string | file/dir name |
| `size` | int64 | bytes, `-1` for dirs or unknown |
| `dir` | bool | `true` if directory |
| `modified` | string | UTC datetime, FZ-parseable format |
| `perms` | string | optional, rendered in pane column |
| `owner` | string | optional |

---

### `result` — generic success/failure reply
| field | type | notes |
|-|-|-|
| `msg` | string | `"result"` |
| `id` | int | |
| `success` | bool | |
| `error` | string | on failure |

Used for `delete`, `rmdir`, `mkdir`, `rename`, `chmod`. On success with a
non-empty `path` tracked in the pending request, FZ invalidates the cache
and re-lists that directory automatically.

---

### `transfer_progress` — in-flight bytes
| field | type | notes |
|-|-|-|
| `msg` | string | `"transfer_progress"` |
| `id` | int | matches the transfer request |
| `bytes` | int64 | cumulative bytes transferred so far — monotonically non-decreasing from 0, NOT a delta-since-last-frame |
| `total_size` | int64 | total bytes expected; required on first progress frame per transfer, ignored on subsequent frames |

**FZ-side semantics:**
- The first frame per transfer-id that carries `total_size > 0` triggers
  a single `Init(total_size, 0, false)` + `SetStartTime()` to upgrade the
  progress bar from indeterminate to a real fill ratio. Subsequent
  frames are progress-only.
- FZ tracks the last cumulative `bytes` value it received per transfer
  and calls `transfer_status_.Update(bytes - last_bytes)` — i.e. converts
  wire-cumulative to fz-delta internally. Emitters MUST send cumulative;
  FZ does the subtraction. Going backwards (`bytes < last_bytes`) is
  clamped to 0 (dropped) to avoid corrupting the offset.
- `total_size` omitted or `-1` → FZ keeps the indeterminate bar.

---

### `transfer_done` — final transfer result
| field | type | notes |
|-|-|-|
| `msg` | string | `"transfer_done"` |
| `id` | int | matches the transfer request |
| `success` | bool | |
| `error` | string | on failure |

On success upload, FZ schedules a debounced (500ms after the last event in
a burst) remote-pane refresh for the upload target directory. Downloads
don't change remote state, so no refresh.

---

### `file_exists` — name collision, ask user
| field | type | notes |
|-|-|-|
| `msg` | string | `"file_exists"` |
| `id` | int | the transfer id (FZ replies with `file_exists_reply` using the same `id`) |
| `download` | bool | `true` if the transfer was a download, `false` for upload |
| `local_path` | string | full local path of the collider |
| `local_size` | int64 | `-1` if unknown |
| `local_time` | string | UTC datetime, optional |
| `remote_name` | string | remote filename (not full path) |
| `remote_size` | int64 | `-1` if unknown |
| `remote_time` | string | UTC datetime, optional |
| `can_resume` | bool | whether `resume` is a valid `action` for this transfer |

FZ surfaces this as the native "File exists" dialog. The user's choice
maps 1:1 to the `IpcFileExistsAction` strings on the reply.

---

### `log` — log line to mirror to FZ's log pane
| field | type | notes |
|-|-|-|
| `msg` | string | `"log"` |
| `level` | string | one of `status`, `command`, `reply`, `error` (defaults to `status`) |
| `text` | string | line contents, no trailing newline |

Broadcast to all sockets; only the primary renders (others drop to avoid
N-way duplicate logging when multiple engines are active).

---

### `remote_state_changed` — unsolicited "something changed under this path"
| field | type | notes |
|-|-|-|
| `msg` | string | `"remote_state_changed"` |
| `session_id` | string | |
| `path` | string | deepest directory whose contents just changed |

Emitted when TheConnector mutates the remote filesystem outside of an
explicit FZ-initiated request — typically when an upload implicitly
creates intermediate directories via `CreateDirectoryRecursive`. No
`id` field; it's not a reply to anything. Idempotent — TheConnector
may emit the same path multiple times (e.g. once per uploaded file
inside a new subtree); FZ coalesces bursts via a ~500ms debounce.

FZ-side behavior:
- Walk every live `CState`. For each CState whose current remote pane
  is either equal to `path` OR an ancestor of `path`, queue a
  `CListCommand(pane_path, "", LIST_FLAG_REFRESH)` on that CState's
  command queue.
- `LIST_FLAG_REFRESH` forces a real re-list even if the cached listing
  is still nominally valid, so the pane reflects the latest server
  state authoritatively.

Why a separate signal instead of an existing reply: TheConnector's
upload path calls `SftpClient.CreateDirectory` walking each missing
path segment and swallows "already exists" errors. That's cheaper
than probe-then-create per segment, but it means the C#-side emitter
can't know which specific segments were new. Emitting one coarse
"something under here changed" signal per upload lets FZ side handle
the ancestor fan-out with a debounced re-list.

---

## Edge cases & invariants

- **Reply without matching request:** drop silently. Do not crash or log
  at error level.
- **Legacy inputs:** FZ accepts `session_state`; TheConnector accepts
  `queue_pause` and `queue_resume`. They are receive-only compatibility
  surfaces and are excluded from the active message sets.
- **Cancel of completed op:** no-op.
- **Multiple concurrent ops per socket:** FZ serializes — one pending op
  per control socket. Concurrent transfers use separate engines, each with
  its own socket and its own `pending_requests_` map.
- **ID reuse across reconnect:** never happens. IDs are monotonic across
  the entire FZ process lifetime.
- **Pipe EOF / write failure:** treated as full disconnect on both sides.
  FZ fires `OnConnectorDisconnect` on the primary socket which cascades to
  UI "disconnected" state.
- **OPTION_TIMEOUT:** disabled (0). There is no FZ-side wall-clock watchdog
  on pending replies. Detection of a hung TheConnector requires either a
  pipe EOF or (future work) a per-request deadline.

---

## Versioning & breaking changes

- Bump the `version` field in `hello` for any breaking wire change.
- Additive fields (new optional field on an existing message) do NOT require
  a version bump, but DO require a note here.
- Both sides MUST tolerate unknown fields in received messages.
- When TheConnector sees a `hello.version` it does not support, it SHOULD
  reply with `log { level: "error", text: "unsupported protocol version N" }`
  and then close the pipe.
