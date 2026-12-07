# FZConnector — Application Surface

FZConnector is a dual-pane FTP/FTPS client. It ships as a companion UI
to **The Connector** (a separate Windows host app that owns SSH
sessions and tunnels) and can also be launched standalone. This
document describes what the app exposes to the user: layout, menus,
panels, shortcuts, settings, and supported command-line options.

---

## 1. Launch

The executable is `fzconnector.exe`. It can start in two modes:

### Standalone mode

Double-click the exe or launch from a shell. The full dual-pane UI
comes up and can browse local files, connect to an FTP/FTPS server via
Quickconnect, and transfer files.

### Connector mode

Triggered by `--ipc-pipe <name>`. The app connects to the named pipe
opened by The Connector and takes commands (server to browse, initial
directories, tab lifecycle) over that pipe. The Quickconnect bar is
hidden in this mode because connections are orchestrated by The
Connector.

### Command-line options

| Option | Description |
| --- | --- |
| `-h` / `--help` | Show help dialog and exit |
| `-v` / `--version` | Print version and exit |
| `-a <path>` / `--local <path>` | Start with the local pane at `<path>` |
| `-l <ask\|interactive>` / `--logontype <…>` | Only with an FTP URL positional arg |
| `--ipc-pipe <name>` | Connect to The Connector via named pipe |
| `--connector-local <path>` | Initial local directory in Connector mode |
| `--close` (Windows) | Close all running instances of FZConnector |
| `--debug-startup` | Write diagnostics to stdout during startup |
| *(positional)* `<FTP URL>` | Optional URL to auto-connect to |

---

## 2. Main window layout

From top to bottom:

1. **Menu bar** — File, Edit, View, Transfer (plus optional Debug).
2. **Toolbar** — Quick access to common toggles and actions.
3. **Quickconnect bar** — Host / Username / Password / Port inputs and
   a Quickconnect button. Hidden in Connector mode.
4. **Message log** — Rolling log of server conversation (toggle).
5. **Dual-pane content area** — Left = local, right = remote. Each
   side is an optional directory tree stacked above a file list. The
   bookmark panels flank this area on the far left and far right.
6. **Transfer queue** — Tabbed: Queued / Failed / Successful (toggle).
7. **Status bar** — Connection state + current server / path info.

Splitters between each region are user-draggable; positions persist.

---

## 3. Menus

### File

| Item | Shortcut | What it does |
| --- | --- | --- |
| Show files currently being edited… | `Ctrl+E` | Opens the edited-files monitor |
| Exit | `Ctrl+Q` | Close FZConnector |

### Edit

| Item | What it does |
| --- | --- |
| Settings… | Open the Preferences dialog (see §11) |
| Directory access permissions… *(macOS only)* | Sandbox userdir grants |

### View

| Item | Shortcut | What it does |
| --- | --- | --- |
| Refresh | `F5` | Refresh local and remote listings |
| Directory listing filters… | `Ctrl+I` | Open the filter editor |
| Directory comparison → Enable | `Ctrl+O` | Turn comparison on/off |
| Directory comparison → Compare filesize / Compare modification time | | Choose mode |
| Directory comparison → Hide identical files | | Filter out matches |
| Filelist status bars | | Show counts/sizes under each pane |
| Toolbar | | Hide/show the toolbar |
| Message log | | Hide/show the log pane |
| Local directory tree | | Hide/show the local tree |
| Remote directory tree | | Hide/show the remote tree |
| Transfer queue | | Hide/show the queue pane |
| Local bookmarks | `Ctrl+Shift+L` | Toggle the left bookmark panel |
| Remote bookmarks | `Ctrl+Shift+R` | Toggle the right bookmark panel |

### Transfer

| Item | Shortcut | What it does |
| --- | --- | --- |
| Process Queue | `Ctrl+P` | Pause or resume the queue runner |
| Default file exists action… | | Pick overwrite behavior for each direction |

### Debug *(only if `OPTION_DEBUG_MENU` is set)*

| Item | What it does |
| --- | --- |
| Clear layout cache | Forces a re-layout computation |
| TLS Ciphers | Shows the list of TLS ciphers the TLS stack offers |

Connection actions (connect, disconnect, cancel) live on the toolbar
and Quickconnect bar; bookmark actions live in the side panels (§7).

---

## 4. Toolbar

Left to right:

- Message log toggle
- Local directory tree toggle
- Remote directory tree toggle
- Transfer queue toggle
- *(separator)*
- Refresh (`F5`)
- Process queue toggle
- Cancel current operation
- *(separator)*
- Filter dialog toggle (right-click toggles the active filter set)
- Directory comparison toggle (right-click switches mode)

All the toggle buttons reflect and drive the same options as the
matching View-menu items. The toolbar itself can be hidden via
**View → Toolbar**.

---

## 5. Local pane

### Local directory tree (top half, optional)

Right-click a folder for: Upload, Add files to queue, Enter directory,
Open (OS-level), Refresh, Create directory, Delete, Rename,
**Save as local bookmark**.

### Local file list (bottom half)

Double-click a directory to descend into it; double-click a file to
upload or open it depending on the configured "File doubleclick
action". Right-click a selection for: Upload / Add to queue, Open,
Edit (opens in the configured external editor and tracks changes),
Enter directory, Create directory (+ enter it), Refresh, Delete,
Rename, **Save as local bookmark**.

Column set, widths, sort order, and visibility are all persistent and
configurable via the header's context menu and the Preferences dialog.

---

## 6. Remote pane

### Remote directory tree (top half, optional)

Right-click a remote folder for: Download, Add files to queue, Refresh,
Create directory (+ enter), Delete, Rename, Copy URL(s) to clipboard,
**Save as remote bookmark**.

### Remote file list (bottom half)

Same model as the local list. Right-click a selection for:
Download / Add to queue, View/Edit, Enter directory, Create
directory / new file, Refresh, Delete, Rename, Copy URL(s) to
clipboard (with or without password), **File permissions…**,
**Save as remote bookmark**.

Drag-and-drop moves files between panes and to/from the OS file
manager (can be disabled in Preferences).

---

## 7. Bookmark panels

Two optional side panels that pin high-level folder paths — one for
the local side (docks on the far left), one for the remote side
(docks on the far right). See `Bookmarks.md` in the testing deploy
folder for the end-user guide. Highlights:

- Four save points — right-click on either tree or either list.
- Double-click (or `Enter`) navigates the pane to the bookmark's path.
- In-panel `F2` rename, `Del` remove, `+` move up, `-` move down.
- Hover a row to see the full path as a tooltip.
- Each panel has a drag sash on its inner edge for resizing.
- Visibility, widths, and the bookmark list itself persist per user.
- Upper limit of 100 bookmarks per panel; duplicates are ignored.

---

## 8. Queue, message log, status bar

- **Queue** is tabbed: Queued (live), Failed (with retry actions),
  Successful (with "clear" action). Column order and widths persist.
  Queue processing can be paused (`Ctrl+P`) and resumed.
- **Message log** shows the FTP command/response conversation plus
  informational and error messages. It can be docked above the panes
  or hosted inside the queue tab strip depending on
  "Messagelog position".
- **Status bar** shows the current server, current remote path,
  encryption state, and any ongoing operation (e.g. "Listing directory
  /foo").

---

## 9. Keyboard shortcuts (global)

| Shortcut | Action |
| --- | --- |
| `F5` | Refresh listings |
| `Ctrl+E` | Show files currently being edited |
| `Ctrl+Q` | Exit |
| `Ctrl+I` | Directory listing filters |
| `Ctrl+O` | Toggle directory comparison |
| `Ctrl+P` | Toggle queue processing |
| `Ctrl+Shift+L` | Toggle Local bookmarks panel |
| `Ctrl+Shift+R` | Toggle Remote bookmarks panel |

In-pane shortcuts (local/remote file list, with focus):

| Shortcut | Action |
| --- | --- |
| `Enter` / double-click | Enter directory / open file |
| `Backspace` | Go up a directory |
| `Del` | Delete selection |
| `F2` | Rename selection |

Bookmark panel shortcuts: see §7.

---

## 10. Settings dialog

Invoked via **Edit → Settings…**. The tree on the left contains:

- **Transfers** — concurrent transfers, file-exists actions,
  throttling, VMS revision stripping.
- **Interface**
  - **Themes** — icon theme and icon scale (25%–400%).
  - **Date/time format** — custom strftime format or locale default.
  - **Filesize format** — base unit (B/KiB/MiB…) and thousands sep.
  - **File lists** — default sort, show parent `..` row,
    double-click action, status-bar visibility, columns shown.
- **File editing** — preferred editor path, custom file
  associations, "always use the default editor" toggle.

OK commits all pages; Cancel rolls them back. Most changes take effect
live without a restart; icon theme/scale triggers a redraw.

---

## 11. File editing integration

"Edit" on a remote file downloads the file to a cache, opens it in the
configured external editor, and watches for writes. On save it offers
to re-upload. Tracked files show up in **File → Show files currently
being edited** where they can be force-uploaded or discarded.

---

## 12. Data locations

All per-user data lives under `%APPDATA%\FZConnector\`:

| File | Purpose |
| --- | --- |
| `fzconnector.xml` | All options: window state, splitter positions, column widths, sorts, bookmarks, editor prefs… |
| `queue.sqlite3` | Persistent queue — survives restart |
| `filters.xml` | Directory listing filters |
| `fileexists.xml` | File-exists dialog decisions |

Cache directories for edited files live in the same tree.

---

## 13. Connector-mode protocol (summary)

When launched with `--ipc-pipe`, FZConnector becomes an IPC peer of
The Connector. The pipe carries JSON-style messages that tell the app
to (a) connect to a specific FTP endpoint, (b) seed local and remote
directories, (c) close tabs, (d) surface state changes back to The
Connector (e.g. remote dir changed). The user-visible effect is that
opening a connection from The Connector drives the tabs in FZConnector
automatically; the Quickconnect bar is hidden because The Connector is
the source of truth.

