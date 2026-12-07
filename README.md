# The Connector portfolio source

A combined source repository for the v8 Connector application, its custom FileZilla-based client, and the native Shell experience.

## Components

- **The Connector v8.1.3** — Windows Forms app with per-device session isolation, reachability checks, SSH/RDP workflows, integrated Fleet Tracker, custom FTP client launch, and Shell windows.
- **FZConnector 6.99.7** — the custom FileZilla-based client source is included in [`clients/FZConnector`](clients/FZConnector). Its GPLv3 and third-party notices are retained with that project.
- **Shell** — session and UI integration lives in `TheConnectorApp/NativeShell`; native companion and build controls live in `tools/native-terminal-app` and `tools/native-terminal`.
- **v9 UI preview** — v9 native UI exploration was underway; it is shown as a development preview, not a shipped release.

| v8 | v9 development preview |
| --- | --- |
| ![v8 device picker](docs/v8-new-device.png) | ![v9 device picker](docs/v9-new-device.png) |

Connection readiness and an RDP session were also checked in a synthetic TestLab. Captures containing lab network details are kept out of this public repository.

## Build

For the .NET app, install the .NET 9 SDK on Windows and run:

```powershell
dotnet build "The Connector.sln"
```

For FZConnector and Shell companion builds, follow the project-specific instructions in [`clients/FZConnector/docs/BUILD.md`](clients/FZConnector/docs/BUILD.md) and [`tools/native-terminal-app/README.md`](tools/native-terminal-app/README.md). The source snapshot does not contain signed release payloads, credentials, real device inventories, or machine-specific deployment data.

## Security

The app uses Windows Credential Manager and strict SSH host-key validation. The default CCS address is a documentation-only address; configure your own environment before using the related workflow. Never commit credentials, private keys, logs, real inventories, or signing material.

## License

The Connector source is shared as a portfolio project; no license grant is made for that source. FZConnector is licensed under GPLv3. Third-party notices and licenses remain with their respective components.
