# The Connector Agent Instructions

These instructions describe the current architecture in this checkout. Do not apply external or stale guidance that assumes Avalonia, `ShellScope`, `WorkspaceScope`, `IShellFacade`, `IWorkspaceFacade`, `IWorkspaceHost`, or `WorkspaceContentViewModel` unless those types are actually introduced in the repo.

## Current Architecture

The Connector is a WinForms desktop app.

- `Program.cs` starts the app with `Application.Run(new Form1())`.
- `Form1` is the shell/controller for the current application.
- `Form1` owns shared UI controls, tab list management, active-tab switching, settings screens, credential UI, quick-link UI, Fleet Tracker docking, and app-level modules.
- `ConnectionContext` is the per-tab session boundary.
- Each `ConnectionContext` owns the modules and services for one selected device/session, including SSH, ping, RDP, FTP/FZConnector IPC, VNC, launch helpers, remote commands, state transitions, and tunnel leases.
- `AppCoordinator` owns connection phase/state coordination inside a `ConnectionContext`.
- Communication between `Form1` and `ConnectionContext` is event/callback/command based, not facade/DI-scope based.

## Ownership Boundaries

- Keep shell/UI concerns in `Form1` or its partial files.
- Keep per-tab device/session behavior in `ConnectionContext` and the modules/services it owns.
- Do not add per-device runtime state directly to global `Form1` fields unless it is purely UI display state for the active tab.
- Do not make modules reach into `Form1`; surface events, callbacks, or small command methods through `ConnectionContext`.
- Do not make one tab's module state global. State that differs by selected tail, IP, tunnel, FTP session, ping loop, or SSH session belongs to the owning `ConnectionContext`.
- When adding new behavior, preserve the existing tab isolation model: switching tabs should restore that tab's selected device, status, ping, launch state, and visible controls without borrowing another tab's state.

## Review Guidance

- Treat the current `Form1` + `ConnectionContext` split as the live architecture.
- A true two-root Shell/Workspace/facade refactor would be a separate planned refactor, not a localized bug fix.
- Do not report the absence of `ShellScope`, `WorkspaceScope`, `IShellFacade`, `IWorkspaceFacade`, or `IWorkspaceHost` as a defect in this codebase.
- If an instruction conflicts with the live source, verify the source first and call out the instruction as stale instead of forcing the code to match it.

## Security And Runtime Boundaries

- Credentials must stay in Windows Credential Manager or short-lived in-memory paths already used by the app.
- SSH, SFTP, CCS command, and shell flows must keep using app-private `known_hosts` validation unless a reviewed design explicitly changes that.
- Interactive OpenSSH launch must keep the current `-F NUL`, `UserKnownHostsFile`, and `StrictHostKeyChecking=yes` behavior unless a reviewed security change replaces it.
- FZConnector is a sidecar dependency. Preserve signed-build same-signer checks and do not replace them with blind process launches. Fleet Tracker is integrated in process; do not reintroduce a Fleet sidecar.
- Raw IPC payload logging is diagnostic-only and must remain disabled by default.

## Testing And Deployment

- Run focused tests for touched behavior. For broad connection/session changes, run the full test project.
- Preserve `Testing_env`; do not use mirror/delete deployment semantics that wipe sidecar folders such as `fzconnector` or Fleet Tracker.
- Treat installer/publish/signing work as deployment-sensitive: verify artifact version, signature, and target path before reporting it ready.
