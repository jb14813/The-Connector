# Development

## Requirements

- Windows
- .NET 9 SDK for The Connector application
- Visual Studio with the .NET desktop workload, or the .NET CLI
- The native toolchain described by the Shell companion build guide
- The FZConnector prerequisites described in its build guide

## Build the Connector app

```powershell
dotnet build "The Connector.sln"
```

## Build companion components

Follow the instructions in `clients/FZConnector/docs/BUILD.md` and `tools/native-terminal-app/README.md` for the custom FileZilla-based client and native Shell companion. Keep the components together when preparing a distribution; build and stage them from source rather than committing generated payloads.

Configure service endpoints for your own environment before using those integrations. Keep real inventory data, credentials, keys, certificates, logs, and deployment payloads outside source control.
