# Native terminal dependency for Connector 7.8.0

This is a private x64 build of the official Microsoft Terminal WPF/HwndTerminal
control, not an unofficial package and not the Windows Terminal application.
Deploy the two DLLs in `TheConnectorApp/Dependencies/Terminal` together, adjacent
to TheConnector executable. Their ABI is intentionally patched and incompatible
with the stock counterpart: never mix a stock native DLL with this WPF DLL.

## Source and tool provenance

- Upstream: https://github.com/microsoft/terminal
- Tag: `v1.24.11911.0` (unsigned upstream tag).
- Commit: `5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc`.
- Tag object: `71e0178a4673a49f75f68689a30c5f6f43f57661`.
- VS 2022 Build Tools 17.14.37614.0; MSBuild 17.14.51.32402;
  MSVC 14.44.35207; Windows SDK target **10.0.22621.0**.
- Official NuGet 7.0.1.1 from
  https://dist.nuget.org/win-x86-commandline/v7.0.1/nuget.exe,
  SHA256 `8DDC8CC04298FA08277EFDCA35373EB158F0C95F5BB1B15EFCAB2B62952028F6`;
  valid Microsoft signature checked before restore.
- `source-inputs/` preserves the upstream NuGet feeds, build/native package
  versions and vcpkg manifest/baseline. These are unmodified inputs, not replacements
  for the corresponding files in the pinned source checkout.

No additional SDK install, SDK override, global framework registration, signing
policy relaxation, or `WindowsTerminalOfficialBuild` setting is part of this build.

## Rebuild

### Fresh reconstruction for the 7.9.1 source-only handoff

Use `build-from-source.ps1` for a complete fresh reconstruction. The historical
incremental recipe below requires prebuilt prerequisites and is not the source
package rebuild gate. From extracted `source/TheConnector`, run:

```powershell
pwsh -NoProfile -File tools/native-terminal/build-from-source.ps1 `
  -SourceRoot C:/short-physical-root/legacy `
  -OutputRoot artifacts/legacy-build-unique `
  -SourcePackageManifestPath C:/extracted-package/MANIFEST.json
```

`SourceRoot` must be a pristine, independent copy of packaged `source/Terminal`,
never the copy patched for the full native app. Use a short physical directory
with an existing space-free 8.3 spelling. Place the pinned signed external
`nuget-7.0.1.exe` beside it. The wrapper authenticates archive/tree/Connector
inputs, applies the exact reviewed `connector-host.patch`, checks all five
LF-normalized postimages, restores the pinned NuGet declarations and checks
package bytes against the separate native-app build-dependency lock. It then
compares every loose package payload with the pinned archive, checking any
alternate lowercase cache layout as well. The same narrow NuGet metadata rules
documented in the full-app build README apply; headers, targets and binaries
are never exempted. It then
builds Host.Proxy and TerminalControl with project references enabled and the
locked compiler/SDK, followed by only the `net8.0-windows` WPF target. Existing
`packages`, `bin` or `obj` directories are rejected, so prior DLLs cannot supply
the missing prerequisites. No original runtime output is copied or deployed.

The fresh `OutputRoot/build-result.json` records absolute `controlDll` and
`wpfDll` paths, their lengths/hashes and source/patch provenance. Install only
those two freshly produced DLLs into the disposable extracted Connector build's
`TheConnectorApp/Dependencies/Terminal`; never overwrite the signed runtime.
Retain failed logs/binlogs. A retry needs another pristine copy and new output
directory. Omit `SourcePackageManifestPath` only for a genuine pristine pinned
Git checkout; explicit archive validation never falls back to that mode.

### Historical incremental dependency recipe

Use the existing ignored `artifacts/native-shell-7.8.0/source` checkout, or acquire
the exact upstream commit in that same repository-local directory. Confirm HEAD
before executing build tools. The complete stock bootstrap/restore sequence and
verified SDK/NuGet provenance are also retained in
`docs/superpowers/plans/2026-09-06-native-shell-dependency-gate.md`.

1. Restore the pinned stock source from its own directory with the verified NuGet:

   ```powershell
   $env:NUGET_RESTORE_MSBUILD_ARGS = '/p:Platform=x64'
   & $terminalNuget restore build/packages.config -ConfigFile NuGet.Config -PackagesDirectory packages
   & $terminalNuget restore OpenConsole.sln -ConfigFile NuGet.Config -PackagesDirectory packages
   & $terminalNuget restore dep/nuget/packages.config -ConfigFile NuGet.Config -PackagesDirectory packages
   ```

   Check every exit code. Restore the caller's previous environment afterward.
   Use upstream vcpkg restoration and signature checks without disabling trust.

2. Resolve the **existing** space-free 8.3 spelling of the source directory as
   `buildSource`; fail if unavailable. Do not relocate the checkout or alter OS
   short-name settings. With `SolutionDir=$buildSource\`, Release configuration,
   `/nr:false /m:1`, build these absolute short project paths in sequence:

   ```text
   src/host/proxy/Host.Proxy.vcxproj                         Platform=x64
   src/cascadia/TerminalControl/dll/TerminalControl.vcxproj Platform=x64
   src/cascadia/WpfTerminalControl/WpfTerminalControl.csproj Platform=AnyCPU
   ```

   Initial builds require project references. Host.Proxy supplies the generated
   handoff header. Serial graph execution avoids duplicate long/short path aliases
   concurrently writing the same PCH. Stock build warnings are documented in the
   dependency gate; do not suppress them or claim they were absent.

3. Apply this exact reviewed patch **once** from the pinned source checkout:

   ```powershell
   git apply --check '<repository>/tools/native-terminal/connector-host.patch'
   git apply '<repository>/tools/native-terminal/connector-host.patch'
   ```

   The patch preserves upstream CRLF context bytes; its local `.gitattributes`
   prevents line-ending conversion. On a patched checkout, verify with
   `git apply --reverse --check` instead of applying it again.

4. From the Connector repository run `tools/native-terminal/build-patched.ps1`.
   It rebuilds only TerminalControlLib, native control DLL and managed WPF wrapper
   against the already-built prerequisites, serially with project references off.
   It validates the upstream commit, existing short path and signing environment.

5. Copy only these files into `TheConnectorApp/Dependencies/Terminal`:

   ```text
   bin/x64/Release/Microsoft.Terminal.Control/Microsoft.Terminal.Control.dll
   bin/AnyCPU/Release/WpfTerminalControl/net8.0-windows/Microsoft.Terminal.Wpf.dll
   ```

   Record new hashes if rebuilt. This is a reproducible source/build recipe, not a
   claim that local MSVC binaries are bit-for-bit deterministic across machines.
   Do not copy PDBs, PRI/WinMD metadata, Terminal.UI/Connection DLLs, Appx files,
   source/build trees or the net472 wrapper into runtime output.

## Exact changes

- Remote OSC52 clipboard-write callback is an explicit no-op, never null.
  Deliberate native selection-copy is unchanged; OSC52 queries remain ignored.
- Output and input callback ABI carry UTF-16 lengths, preserving embedded NUL.
  Input callbacks borrow native memory synchronously; managed code copies it.
- Right-click paste normalizes CRLF/LF to CR and strips clipboard ESC characters.
  It frames the result only when the terminal enables bracketed paste. This is a
  deliberate user action; ordinary multiline paste can execute shell lines.
- Public WPF disposal releases HwndHost, stops its blink timer, detaches the
  connection and event handlers, and ignores pending scrollbar dispatcher work.
- Zero-width **or** zero-height window-position resizes are ignored.
- Hyperlink activation is not added. No ANSI parser, prompt/password heuristic,
  transport, credentials or command/content logging is added.

## Measured .NET 9 dependency closure

Real x64 .NET 9 ElementHost tests created visible native child HWNDs, parsed
output, generated terminal replies, resized, hid/showed, preserved scrollback
and selection, and explicitly destroyed the hosts. Process module enumeration
loaded exactly these two `Microsoft.Terminal.*` DLLs and no Microsoft.UI.Xaml or
WebView2 WPF module. WPF loaded from Microsoft.WindowsDesktop.App **9.0.19**;
the net8 wrapper did not require a separate .NET 8 runtime.

| Shipping input | Bytes | SHA256 (unsigned dependency input) |
| --- | ---: | --- |
| Microsoft.Terminal.Control.dll | 1659904 | `15B0B5F7E4E9DFE4C7E34ADFC2AB3D92A77A2428D3F5461DBF31E3ED757FD297` |
| Microsoft.Terminal.Wpf.dll | 24064 | `234EB82378B3F26F648F4C21C5CF33ADB72CDB057DB3882D3057D84BD1A9FA3D` |

Total renderer payload: **1,683,968 bytes** (about 1.61 MiB), excluding release
signatures/licenses and the self-contained .NET/WPF runtime. This proves local
Windows runtime closure, not clean-machine OS support or final release size.
Release packaging must preserve the app's signing/compliance gates and measure
the complete self-contained payload independently.

## License/source inputs for release compliance

All paths in the source column are relative to the pinned source checkout.
The copies in `licenses/` are verbatim. Include appropriate notices in the release;
do not assume Terminal's root MIT license covers every dependency.

| Component/version | Source input | Copy in licenses/ |
| --- | --- | --- |
| Microsoft Terminal pinned commit | `LICENSE`, `NOTICE.md` | `Terminal-LICENSE.txt`, `Terminal-NOTICE.md` |
| CppWinRT 2.0.250303.1 | `packages/Microsoft.Windows.CppWinRT.2.0.250303.1/LICENSE` | `CppWinRT-LICENSE.txt` |
| WIL 1.0.240122.1 | `packages/Microsoft.Windows.ImplementationLibrary.1.0.240122.1/LICENSE`, `ThirdPartyNotices.txt` | `WIL-LICENSE.txt`, `WIL-ThirdPartyNotices.txt` |
| Microsoft.UI.Xaml 2.8.4 build input | `packages/Microsoft.UI.Xaml.2.8.4/license.txt` | `Microsoft.UI.Xaml-license.txt` |
| CLI11 2.4.2 | `obj/x64/vcpkg/x64-windows-static/share/cli11/copyright` | `cli11-copyright.txt` |
| cmark 0.30.3 | `obj/x64/vcpkg/x64-windows-static/share/cmark/copyright` | `cmark-copyright.txt` |
| fmt 11.1.4 | `obj/x64/vcpkg/x64-windows-static/share/fmt/copyright` | `fmt-copyright.txt` |
| JsonCpp 1.9.5 | `obj/x64/vcpkg/x64-windows-static/share/jsoncpp/copyright` | `jsoncpp-copyright.txt` |
| Microsoft GSL 3.1.0 | `obj/x64/vcpkg/x64-windows-static/share/ms-gsl/copyright` | `ms-gsl-copyright.txt` |

Microsoft.UI.Xaml terms are retained conservatively for review of generated/build
inputs; no XAML framework DLL, PRI or Appx is shipped. The restored package's
terms must not be relabeled MIT. Final application license/SBOM bundling belongs
to the release packaging task.

## Verification

```powershell
dotnet test TheConnectorApp.Tests/TheConnectorApp.Tests.csproj --no-restore --filter FullyQualifiedName~NativeShell
dotnet build TheConnectorApp/TheConnectorApp.csproj --no-restore -c Release -warnaserror
```

Tests are serialized on isolated STA threads, use offscreen non-taskbar forms,
preserve/restore clipboard formats, and change only the test thread's keyboard
state. Native copy is checked against actual Win32 CF_UNICODETEXT rather than
an OLE clipboard cache. They do not connect SSH or launch the main application.
Verified gestures: drag-select then right-click copies; right-click without a
selection pastes; mouse wheel scrolls; Ctrl+C sends ETX; Ctrl+Space sends NUL.
No Ctrl+Shift+C/V gesture is claimed. Human visual/interactive release acceptance
is still required; this dependency task is not deployment.
