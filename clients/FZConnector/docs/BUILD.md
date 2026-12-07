# Custom FileZilla Client - Build Guide

## Overview

Custom FileZilla 3.70.0 client built as a companion app for The Connector. FileZilla provides the FTP/SFTP dual-pane file browser UI while The Connector owns SSH connections, tunnels, and credentials.

## Prerequisites

- **MSYS2** installed at `C:\msys64`
- **MinGW-w64 toolchain** (GCC, make, autotools)

### Install MSYS2 Packages

Open MSYS2 MINGW64 terminal and run:

```bash
pacman -S --noconfirm \
  mingw-w64-x86_64-gcc \
  mingw-w64-x86_64-make \
  mingw-w64-x86_64-pkg-config \
  mingw-w64-x86_64-wxwidgets3.2-msw \
  mingw-w64-x86_64-wxwidgets3.2-msw-libs \
  mingw-w64-x86_64-wxwidgets3.2-common \
  mingw-w64-x86_64-wxwidgets3.2-common-libs \
  mingw-w64-x86_64-sqlite3 \
  mingw-w64-x86_64-nettle \
  mingw-w64-x86_64-gnutls \
  mingw-w64-x86_64-gmp \
  mingw-w64-x86_64-libidn2 \
  mingw-w64-x86_64-zlib \
  mingw-w64-x86_64-boost \
  mingw-w64-x86_64-libfilezilla \
  mingw-w64-x86_64-gettext \
  make autoconf automake libtool gettext gettext-devel pkg-config
```

### ccache (recommended)

A 2.7x rebuild speedup is available via [ccache](https://ccache.dev/). The MSYS2 `mingw-w64-x86_64-ccache` package can lag upstream — install directly from the upstream Windows zip instead.

**Install:** download the latest `ccache-X.Y.Z-windows-x86_64.zip` from https://ccache.dev/, extract, and copy `ccache.exe` into `C:\msys64\mingw64\bin\`.

**Configure (one-time):** the MSYS2 MinGW64 login shell strips `USERPROFILE`, so ccache cannot find its default cache dir. Set `CCACHE_DIR` explicitly and tune for our build:

```bash
mkdir -p /c/Users/<you>/.ccache
CCACHE_DIR='C:\Users\<you>\.ccache' ccache --max-size=5G
CCACHE_DIR='C:\Users\<you>\.ccache' ccache --set-config=compiler_check=content
CCACHE_DIR='C:\Users\<you>\.ccache' ccache --set-config=sloppiness=pch_defines,time_macros,include_file_mtime,include_file_ctime,locale
```

The `sloppiness` flags are **required** — without `pch_defines` and `time_macros`, ccache marks every PCH-using compile (which is most of them, since `--enable-precomp` defaults on) as uncacheable and provides effectively zero speedup. With sloppiness enabled, hit rate is ~99% on a clean rebuild.

`compiler_check=content` is more reliable than the default mtime check when MSYS2 packages get updated.

**Use:** prefix `CCACHE_DIR=...` plus wrapped `CC`/`CXX` to the configure call. The `CC`/`CXX` substitution propagates to the generated Makefiles, and `CCACHE_DIR` is inherited by every recursive sub-make.

```bash
CCACHE_DIR='C:\Users\<you>\.ccache' \
CC='ccache gcc' CXX='ccache g++' \
../configure ...
```

**Measured (4-thread MinGW64, ~175 MB unstripped exe, system at idle):**

| Scenario | configure | make | total |
|---|---|---|---|
| Cold, no ccache, no autoconf cache | ~145-230s | ~75-145s | ~220-370s |
| Warm autoconf cache + warm ccache | ~135-210s | ~25-105s | ~160-315s |

Wall-clock varies significantly with system load (other build/IDE/AV activity can double the numbers). The structural wins are: ccache hits 99% of cacheable compiles when source is unchanged, and the autoconf cache eliminates ~10-20s of probe re-runs per reconfigure. Best case observed for a clean rebuild after a cache-warming pass: 27s make. Typical mid-day under light load: 50-100s make.

Configure itself isn't ccache-cacheable; expect ~135-150s for autoconf probes (the libfilezilla sub-configure dominates). The autoconf `--cache-file` pinned at `/c/filezillabuild/.config.cache` shaves additional time on subsequent reconfigures.

## Source Patches

The following patches were applied to the stock FileZilla 3.70.0 source:

| File | Change | Reason |
|------|--------|--------|
| `configure.ac` | libfilezilla >= 0.54.0 (was 0.55.0) | MSYS2 has 0.54.1 |
| `configure.ac` | fzssh made optional | fzssh not available, SFTP disabled |
| `fzssh_stub/fzssh/*.hpp` | Stub type definitions | Provides empty fz::ssh types so UI compiles |
| `src/engine/proxy.cpp` + `proxy.h` | SSHProxy wrapped in `#ifdef ENABLE_SFTP` | SSH proxy needs real fzssh |
| `src/commonui/hostkey_store.cpp` | PuTTY import disabled | Needs libfilezilla 0.55+ regkey iterator |
| `src/interface/sitemanager_controls.cpp` | Stub LoadKeyfile | Defined in SFTP-only source file |
| `src/interface/resources/Makefile.am` | `--use-temp-file` on windres | Known MSYS2 windres popen bug |

## Build

```bash
# From MSYS2 MINGW64 terminal
cd /c/filezillabuild
mkdir -p compile && cd compile

CXXFLAGS='-I/c/filezillabuild/fzssh_stub' \
CPPFLAGS='-I/c/filezillabuild/fzssh_stub' \
../configure \
  --cache-file=/c/filezillabuild/.config.cache \
  --disable-sftp \
  --disable-storj \
  --with-wx-config=/mingw64/bin/wx-config-3.2

make -j$(nproc)
```

### Autoconf cache (`--cache-file`)

`--cache-file=/c/filezillabuild/.config.cache` persists autoconf's toolchain
probe results (clock_gettime, regex, atomic, thread_local, libtool linker
capabilities, ICOPYHOOKW, etc.) across reconfigures. On this tree it cuts
configure wall time from ~2m31s (cold) to ~2m14s (warm) — about 11% off
each reconfigure. Invalidate the cache (`rm /c/filezillabuild/.config.cache`)
after MSYS2/pacman updates that change the toolchain, since stale probe
results can otherwise hide real environment changes.

## Run

```bash
export PATH='/mingw64/bin:/c/filezillabuild/compile/src/engine/.libs:/c/filezillabuild/compile/src/commonui/.libs:$PATH'
export FZ_DATADIR='/c/filezillabuild/src/interface'
/c/filezillabuild/compile/src/interface/.libs/filezilla.exe
```

## Binary Location

- **Executable:** `C:\filezillabuild\compile\src\interface\.libs\filezilla.exe`
- **Resource files:** `C:\filezillabuild\src\interface\resources\`

## Architecture Plan

1. **Phase 1 (DONE):** Build FileZilla from source
2. **Phase 2:** Add IPC listener (named pipe) for secure credential handoff and session control from The Connector
3. **Phase 3:** Strip unneeded features (update checker, storj, etc.)
4. **Phase 4:** Wire to The Connector's tunnel endpoints for FTP/SFTP data transfer
