# Build Dependencies

FileZilla custom build (version 5.99.10, forked from 3.70.0).
Build host: MSYS2 MINGW64 on Windows 11.

Dependency versions pinned as of 2026-04-14.

---

## Vendored (in-tree, no external package needed)

| Component       | Version | Location                         | Notes                                 |
|-----------------|---------|----------------------------------|---------------------------------------|
| libfilezilla    | 0.55.3  | `src/libfilezilla/`              | Sub-configure, built as part of tree  |
| pugixml         | 1.11.0  | `src/pugixml/`                   | `--with-pugixml=builtin`              |
| nlohmann/json   | 3.12.0  | `src/include/nlohmann/`          | Header-only                           |

## External (MSYS2 packages, must be installed)

### Toolchain

| Package                           | Version   | Role                |
|-----------------------------------|-----------|---------------------|
| mingw-w64-x86_64-gcc              | 15.2.0-13 | C/C++ compiler      |
| mingw-w64-x86_64-gcc-libs         | 15.2.0-13 | GCC runtime DLLs    |

### Libraries

| Package                                    | Version   | Used by            | Link type   |
|--------------------------------------------|-----------|--------------------|-------------|
| mingw-w64-x86_64-wxwidgets3.2-msw          | 3.2.10-1  | UI (interface)     | Shared      |
| mingw-w64-x86_64-sqlite3                   | 3.52.0-1  | Settings storage   | Shared      |
| mingw-w64-x86_64-gnutls                    | 3.8.12-1  | TLS (via libfz)    | Shared      |
| mingw-w64-x86_64-nettle                    | 3.10.2-1  | Crypto (via GnuTLS)| Shared      |
| mingw-w64-x86_64-gmp                       | 6.3.0-2   | Bignum (via Nettle)| Shared      |
| mingw-w64-x86_64-libidn2                   | 2.3.8-4   | IDN hostname norm  | Shared      |
| mingw-w64-x86_64-zlib                      | 1.3.2-2   | Compression        | Shared      |
| mingw-w64-x86_64-gettext-runtime           | 1.0-1     | i18n               | Shared      |

### Build-only tools

| Package                                    | Version   | Role                |
|--------------------------------------------|-----------|---------------------|
| make                                       | (MSYS2)   | Build driver        |
| autoconf / automake / libtool              | (MSYS2)   | Autotools           |
| mingw-w64-x86_64-pkg-config               | (MSYS2)   | Lib detection       |

## NOT required (disabled at configure time)

| Feature          | Configure flag              | Reason                              |
|------------------|-----------------------------|-------------------------------------|
| SFTP             | `--disable-sftp`            | fzssh not available; stub used      |
| Storj            | `--disable-storj`           | Not needed                          |
| Auto-update      | `--disable-autoupdatecheck` | Custom build, no update server      |
| Manual update    | `--disable-manualupdatecheck` | Same                              |
| Locales          | `--disable-locales`         | English only                        |
| Shell extension  | `--disable-shellext`        | Not needed                          |

## Runtime DLLs

When deploying the built binary outside MSYS2, the following DLLs from
`C:\msys64\mingw64\bin\` must be co-located with `filezilla.exe`:

- `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, `libwinpthread-1.dll` (GCC runtime)
- `wxmsw32u_*.dll` (wxWidgets)
- `libsqlite3-0.dll`
- `libgnutls-30.dll`, `libnettle-8.dll`, `libhogweed-6.dll`, `libgmp-10.dll`
- `libidn2-0.dll`
- `zlib1.dll`
- `libintl-8.dll` (gettext)

The exact set may vary; use `ldd filezilla.exe` inside the MSYS2 shell to
confirm the full dependency list.

## Vendoring sqlite3 (considered, deferred)

The sqlite3 amalgamation is ~250K lines of C. Vendoring it would eliminate the
`mingw-w64-x86_64-sqlite3` package dependency but adds significant in-tree
bulk. The current approach links against the MSYS2 shared library and pins the
version here. If full vendoring is needed later, download the amalgamation from
https://www.sqlite.org/download.html and place `sqlite3.c` + `sqlite3.h` into
`src/sqlite/`, then adjust `src/engine/Makefile.am` to compile it and drop the
`-lsqlite3` link flag.
