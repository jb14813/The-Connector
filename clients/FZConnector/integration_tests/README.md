# FZConnector Integration Contracts

This directory contains the repeatable tests for the native and real-process Connector/FZConnector boundary.

## Prerequisites

- Windows with .NET 9 SDK.
- MSYS2 MinGW64 runtime/compiler, normally `C:\msys64\mingw64\bin`.
- A freshly built Release `fzconnector.exe` from this checkout.

## Run

From the repository root:

```powershell
.\integration_tests\run.ps1 `
  -FzConnectorExe .\compile\src\interface\fzconnector.exe `
  -DataDirectory .\src\interface `
  -RuntimeDirectory C:\msys64\mingw64\bin
```

Add `-StressIterations 5` to run the complete real-process suite five times.

The runner compiles the native message-accumulator test with warnings as errors, starts only the exact executable supplied, gives every process a unique named pipe and isolated APPDATA/LOCALAPPDATA root, and rejects newly leaked matching processes or profile roots.

Run the cross-repository protocol/source check from a The Connector checkout:

```powershell
.\tools\Test-IpcProtocolConformance.ps1 -FzConnectorRoot C:\filezillabuild
```

That command compares both message constant sets, the intentionally retained
legacy receive-only inputs, overwrite actions, protocol version, 64 MiB frame
cap, and the message-mode framing language in `PROTOCOL.md`.

## Covered contracts

- Native fragment ordering and the 64 MiB logical receive cap.
- Native callback admission, terminal close, idempotence, and suppression of UI work queued before close.
- Real `hello` protocol/version handshake.
- Exact `open_session` / `session_ack` correlation.
- Reader survival after malformed JSON and wrong-typed JSON.
- A valid logical frame larger than the former 1 MiB read buffer.
- Two simultaneously running FZConnector processes with isolated pipes and session IDs.
- Explicit teardown of the exact process and its isolated profile root.

FZ-initiated cancellation is not exposed as a Connector-to-FZ pipe command: `cancel` is emitted by FZ after its UI/engine receives a local cancel request. The separate H-003 lifecycle review owns deterministic shutdown/callback coverage rather than this suite claiming an unreachable protocol path.
