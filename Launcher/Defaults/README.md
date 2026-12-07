# Installer defaults

Publish `terminal/saved-commands.json` to `Testing_env/Defaults/terminal/saved-commands.json`, beside the existing `app` and `fzc` defaults. Keep `Defaults` next to `Installer.exe`, outside the application payload. Defaults are applied during installation or a version update.

Shell commands are stored at `%LOCALAPPDATA%\TheConnector\Terminal\saved-commands.json`; FileZilla settings and bookmarks are stored at `%LOCALAPPDATA%\TheConnector\fzconnector\fzconnector.xml`. Both survive application updates.

The installer adds new catalog entries and preserves user names, command text, paths, folders, ordering, and display settings. It remembers supplied defaults separately so subsequent updates do not restore entries users changed or deleted. Other app JSON defaults are copied only when the user file does not exist.

Keep shell command and folder IDs stable. Editing a shipped ID's label or command text does not replace a user's copy. Use a new ID only for a genuinely new default. FileZilla bookmark identity is its side (local or remote) and exact path. Retain the same path for an existing default; a different path represents a new bookmark.

For an existing FileZilla configuration with no defaults history, the first merge records the current shipped bookmarks as already supplied. It preserves that configuration without restoring missing bookmarks, which could have been deliberately removed. Subsequent new bookmarks are added. A new configuration receives the defaults normally.

The initial shell catalog includes a VNC folder with `vncserver -kill :1`, followed by disk, uptime, and memory commands. All entries use the sidebar's normal paste-only action.

Run the installer merge fixtures without launching the installer:

```powershell
powershell -NoProfile -File tools/tests/Test-InstallerDefaults.ps1
```
