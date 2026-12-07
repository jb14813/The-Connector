# Native Shell companion

This project contains the Connector-owned Shell integration and the source overlays used to extend the upstream Windows Terminal companion.

## Source layout

- `TheConnectorApp/NativeShell` owns SSH session lifetimes, channel isolation, tabs, window state, and trusted companion launch.
- `tools/native-terminal-app` contains the companion patch set, build scripts, and runtime-manifest tooling.
- `tools/native-terminal` contains the dependency locks and third-party license records.
- `tools/tests` contains focused source-level checks and native harnesses.

The upstream Windows Terminal source is not duplicated here. The build scripts identify the required revision and verify the patch inputs before producing a local build. Follow the pinned source and dependency instructions in `build-release.ps1` and `build-dependencies.lock.json`; keep build outputs outside the source tree.

The companion uses authenticated SSH channels owned by the Connector. Separate Shell and CCS-Shell owners limit sessions per active device tab. Disconnecting or closing the parent tab revokes those sessions. Shell commands run with the remote account's permissions, so connect only to systems where that access is intended.

No signed runtime payload or signing key is included in this repository.
