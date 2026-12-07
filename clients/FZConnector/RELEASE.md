# Release build & deploy

The canonical release recipe for FZConnector. Run from MSYS2's MINGW64 shell (Git Bash will not work — its `/usr` is a different tree and lacks the autoconf modules). When invoking from outside MSYS2, wrap as:

```bash
/c/msys64/usr/bin/env MSYSTEM=MINGW64 CHERE_INVOKING=1 /c/msys64/usr/bin/bash -lc '...'
```

## 1. Bump version

Edit the `AC_INIT` version in `configure.ac`, then regenerate `configure`:

```bash
autoreconf -i
```

Confirm the generated package and resource versions before signing:

```bash
grep '^AC_INIT' configure.ac
./compile/src/interface/fzconnector.exe --version
```

## 2. Clean source tree

Prior in-tree builds (e.g. running `autoreconf && ./configure` directly inside `src/libfilezilla/`) leave `.lo`/`.la`/`.o`/`.Plo`/`Makefile`/`version.rc` files scattered across `src/`. VPATH lookup picks them up during out-of-tree builds and produces stale data ("not a valid libtool object" link errors, or stale version numbers compiled into the exe). Always scrub before a release build:

```bash
cd /c/filezillabuild
git clean -fdx -e compile -e autom4te.cache
```

## 3. Configure (release flags)

```bash
rm -rf compile && mkdir compile && cd compile
CXXFLAGS='-O2 -DNDEBUG -DFZ_STATIC_LINKING -I/c/filezillabuild/fzssh_stub' \
CPPFLAGS='-DFZ_STATIC_LINKING -I/c/filezillabuild/fzssh_stub' \
LDFLAGS='-static-libgcc -static-libstdc++' \
../configure \
  --cache-file=/c/filezillabuild/.config.cache \
  --disable-shared --enable-static \
  --disable-sftp --disable-storj \
  --with-wx-config=/mingw64/bin/wx-config-3.2
```

`--cache-file=/c/filezillabuild/.config.cache` persists autoconf's toolchain
probe results across reconfigures (cuts a fresh configure from ~2m31s cold
to ~2m14s warm — about 11% off each cycle). Invalidate with
`rm /c/filezillabuild/.config.cache` after MSYS2/pacman updates that change
the toolchain, otherwise stale probes can mask real environment changes.

Why each flag matters:

- `-O2 -DNDEBUG` — release optimization, drops asserts.
- `-DFZ_STATIC_LINKING` — **required**. Without it, libfilezilla headers (see `src/libfilezilla/lib/libfilezilla/visibility_helper.hpp:64`) decorate symbols as `__declspec(dllimport)` and the link fails with `__imp_*` undefined references against the static archives.
- `-static-libgcc -static-libstdc++` — removes `libgcc_s_seh-1.dll` and `libstdc++-6.dll` from the runtime dep set.
- `--disable-shared --enable-static` — makes libtool produce `.a` archives instead of `.dll`, so the private libs (`libfzclient-private`, `libfzclient-commonui-private`, `libfilezilla`) are baked into the exe.

## 4. Build

```bash
make -j$(nproc)
```

Check for the exe directly:

```bash
ls -la src/interface/fzconnector.exe
```

Note the path: in static-link mode libtool puts the exe in `src/interface/fzconnector.exe`, **not** `src/interface/.libs/fzconnector.exe` (debug/dynamic-link does use `.libs/`).

## 5. Strip

```bash
strip --strip-unneeded /c/filezillabuild/compile/src/interface/fzconnector.exe
```

Result: ~13.7 MB. Compare to debug build at ~98 MB unstripped.

## 6. Sign

The production keypair alias is **`ev_public`** in DigiCert ONE Signing
Manager. Its certificate auto-renews, so release automation must select the
keypair alias rather than pinning a certificate thumbprint or relying on a
certificate installed in the CurrentUser store.

Run these checks in PowerShell before signing:

```powershell
smctl healthcheck
smctl keypair list --dynamic-auth --filter alias=ev_public
smctl certificate list --dynamic-auth --filter certificate_status=ACTIVE
```

The keypair row must be `ONLINE` and identify its current certificate. A
static-credential warning from `healthcheck` does not prove the dynamic client
path is unavailable; the two `--dynamic-auth` list commands and the actual sign
operation are the authoritative checks for this workflow.

Sign the stripped executable through the rotating keypair. Simplified signing
uses SHA-256 and an RFC 3161 DigiCert timestamp by default:

```powershell
smctl sign --simple --dynamic-auth --keypair-alias ev_public `
  --input 'C:\filezillabuild\compile\src\interface\fzconnector.exe'
```

Never substitute a self-signed development certificate for a release.

## 7. Deploy

Replace **only** the exe. The adjacent DLLs and `resources/` dir come from a prior install and don't change between releases:

```bash
cp /c/filezillabuild/compile/src/interface/fzconnector.exe \
   '/c/Users/jb148/Desktop/Projects/The Connector/Testing_env/TheConnector/fzconnector/fzconnector.exe'
```

Do **not** make a backup of the prior exe — git history is the backup.

## 8. Verify before and after deploy

Run the repository verifier on the build artifact **before** copying it:

```powershell
pwsh -NoProfile -File .\release\Verify-ReleaseArtifact.ps1 `
  -ArtifactPath .\compile\src\interface\fzconnector.exe `
  -ExpectedVersion 6.99.7
```

Record the reported SHA-256 hash and signer thumbprint. The verifier requires a
valid Authenticode chain, the The Connector publisher subject, a currently valid
signing certificate, a timestamp certificate, the requested file version, and
Windows `signtool /pa` validation.

After the additive copy in step 7, run the same verifier against the staged
path and require the SHA-256 hash to match the pre-deploy value:

```powershell
pwsh -NoProfile -File .\release\Verify-ReleaseArtifact.ps1 `
  -ArtifactPath 'C:\Users\jb148\Desktop\Projects\The Connector\Testing_env\TheConnector\fzconnector\fzconnector.exe' `
  -ExpectedVersion 6.99.7
```

Certificate thumbprints are evidence to record, not a reusable selector. A
normal DigiCert renewal changes the thumbprint while preserving the expected
publisher subject and the `ev_public` keypair policy.

## DLL deps (sanity check)

A correctly-built release exe imports only these MSYS2 DLLs (everything else is system Win32):

- `libsqlite3-0.dll`
- `libwinpthread-1.dll`

If `objdump -p fzconnector.exe | grep 'DLL Name:'` shows `libfilezilla-53.dll`, `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, `libfzclient-*.dll`, or `wxmsw32u_*.dll`, the build dropped to dynamic linking — re-check the configure flags.
