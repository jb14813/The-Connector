AC_INIT([FZConnector],[6.99.7],[jacob.burrows@example.invalid],[fzconnector],[])

ENGINE_VERSION="$PACKAGE_VERSION"

AH_TOP([
#ifndef FILEZILLA_CONFIG_HEADER
#define FILEZILLA_CONFIG_HEADER
])
AH_BOTTOM([
#endif
])
AC_CONFIG_HEADERS([config/config.h])
AC_CONFIG_MACRO_DIR([m4])
AC_CONFIG_AUX_DIR(config)
AM_INIT_AUTOMAKE([dist-xz no-dist-gzip nostdinc])

AC_CANONICAL_HOST

AC_PROG_CXX
AM_PROG_CC_C_O
AC_PROG_INSTALL

LT_INIT([disable-static])
LT_LANG([C++])

AC_CACHE_SAVE

buildmain="yes"

# Check if we're on Windows. This fork is permanently Windows-only;
# the FZ_WINDOWS conditional is kept so the vendored libfilezilla
# Makefile.am can still distinguish platforms when consumed standalone.
if echo $host_os | grep 'cygwin\|mingw\|^msys$' > /dev/null 2>&1; then
  windows=1
else
  AC_MSG_ERROR([FZConnector is Windows-only. host_os=$host_os is not supported.])
fi

  if test "X$GCC" = Xyes; then
    AX_APPEND_FLAG(-Wall, CFLAGS)
    AX_APPEND_FLAG(-g, CFLAGS)
    AX_APPEND_FLAG(-Wall, CXXFLAGS)
    AX_APPEND_FLAG(-g, CXXFLAGS)
  fi

  # Check for C++17 support
  AX_CXX_COMPILE_STDCXX_17([noext],[mandatory])

  # Add build information to config.h
  # ---------------------------------

  # Add host to config.h
  AC_DEFINE_UNQUOTED(USED_HOST, ["$host"], [Host system under which the program will run.])
  AC_DEFINE_UNQUOTED(USED_BUILD, ["$build"], [Build system under which the program was compiled on.])

  # Add used CXXFLAGS to config.h
  AC_DEFINE_UNQUOTED(USED_CXXFLAGS, ["$CXXFLAGS"], [Define to the used CXXFLAGS to compile this package.])

  # Get compiler (version)
  AH_TEMPLATE(USED_COMPILER, [Define to name and version of used compiler])
  if COMPILER=`$CC --version | head -n 1`; then
    AC_DEFINE_UNQUOTED(USED_COMPILER, ["$COMPILER"])
  fi

  # Require pkg-config
  # ------------------
  PKG_PROG_PKG_CONFIG
  if test -z "$PKG_CONFIG"; then
    AC_MSG_ERROR([pkg-config not found. pkg-config is required to check for some dependencies.])
  fi

  # libfilezilla is vendored at src/libfilezilla/. A sub-configure builds
  # the trimmed-down version (crypto/TLS/networking stripped) we link
  # against as a local library. No pkg-config probe — the parent build
  # points at the local include dir and the local built .la.
  LIBFILEZILLA_CFLAGS='-I$(top_srcdir)/src/libfilezilla/lib -I$(top_builddir)/src/libfilezilla/lib'
  LIBFILEZILLA_LIBS='$(top_builddir)/src/libfilezilla/lib/libfilezilla.la'
  AC_SUBST(LIBFILEZILLA_CFLAGS)
  AC_SUBST(LIBFILEZILLA_LIBS)

  # libfzssh-client: probe removed — SFTP is permanently disabled (--disable-sftp).
  # Empty LIBFZSSH_CFLAGS/LIBFZSSH_LIBS keep Makefile.am references resolvable.
  AC_SUBST(LIBFZSSH_CFLAGS, [])
  AC_SUBST(LIBFZSSH_LIBS, [])

  # Detect wxWidgets
  # ----------------

  AM_OPTIONS_WXCONFIG

  MIN_WX_VERSION="3.2.1" # Do not downgrade this. wx 3.2.0 and older have too many known and fixed bugs affecting FileZilla.
    AM_PATH_WXCONFIG([$MIN_WX_VERSION], [wxWin=1], , [aui,xrc,adv,core,xml,base], [--unicode=yes --universal=no --static=yes])
    if test "$wxWin" != 1; then
      AC_MSG_ERROR([
        wxWidgets must be installed on your system
        but either the wx-config script couldn't be found or
        no compatible wxWidgets configuration has been installed.

        Compatible wxWidgets configurations are the unicode builds
        of wxGTK, wxMac and wxMSW.

        Please check that wx-config is in path, the directory
        where wxWidgets libraries are installed (returned by
        'wx-config --libs' command) is in LD_LIBRARY_PATH or
        equivalent variable and wxWidgets version is $MIN_WX_VERSION or above.
      ])
    fi
    if test "${WX_VERSION_MAJOR}.${WX_VERSION_MINOR}" = "3.3"; then
      AC_MSG_ERROR([You must use wxWidgets 3.2.x, development versions of wxWidgets are not supported.])
    fi

    # --universal=no doesn't work correctly, it still accepts universal builds. Reject it manually here.
    if echo "$WX_CPPFLAGS" | grep __WXUNIVERSAL__ > /dev/null; then
      AC_MSG_ERROR([wxUniversal is not acceptable as flavour of wxWidgets. Please recompile wxWidgets with --disable-universal])
    fi
    if echo "$WX_CPPFLAGS" | grep __WXMOTIF__ > /dev/null; then
      AC_MSG_ERROR([wxMotif is not acceptable as flavour of wxWidgets. Please recompile wxWidgets with the GTK flavour])
    fi

    AC_LANG_PUSH(C++)
    CPPFLAGS_OLD="$CPPFLAGS"
    CXXFLAGS_OLD="$CXXFLAGS"
    CPPFLAGS="$CPPFLAGS $WX_CPPFLAGS"
    CXXFLAGS="$CXXFLAGS $WX_CXXFLAGS_ONLY"

    AC_MSG_CHECKING([positional printf argument support in wxWidgets])
    AC_COMPILE_IFELSE(
      [AC_LANG_PROGRAM([[
          #include <wx/wx.h>
          #if !wxUSE_PRINTF_POS_PARAMS
            #error wx compiled without wxUSE_PRINTF_POS_PARAMS
          #endif
        ]])],
        AC_MSG_RESULT([yes]),
        [
          AC_MSG_RESULT([no])
          AC_MSG_FAILURE([Positional printf argument support in wxWidgets is required by FileZilla. Please rebuild wxWidgets and pass --enable-printfposparam to its configure script.])
        ]
      )

    AC_MSG_CHECKING([GUI support in wxWidgets])
    AC_COMPILE_IFELSE(
      [AC_LANG_PROGRAM([[
          #include <wx/wx.h>
          #if !wxUSE_GUI
            #error wx compiled without wxUSE_GUI
          #endif
        ]])],
        AC_MSG_RESULT([yes]),
        [
          AC_MSG_RESULT([no])
          AC_MSG_FAILURE([GUI support in wxWidgets is required by FileZilla. Please rebuild wxWidgets and pass --enable-gui to its configure script.])
        ]
      )

    CPPFLAGS="$CPPFLAGS_OLD"
    CXXFLAGS="$CXXFLAGS_OLD"
    AC_LANG_POP

    AC_SUBST(WX_CONFIG_WITH_ARGS)

    AC_CACHE_SAVE

  if test "$windows" = "1"; then
    FZ_CHECK_ICOPYHOOKW
  fi

  # Check for windres on MinGW builds
  # ---------------------------------

  AC_CHECK_TOOL([WINDRES], [windres])
  if test "x$WINDRES" = "x"; then
    AC_MSG_ERROR([windres could not be found, please make sure this program is within your path.])
  fi
  AC_SUBST(WINDRES)

  # Set version macros
  # ------------------

  # version.rc.in needs a major, minor and micro version number
  vnumber=${PACKAGE_VERSION%-*}
  PACKAGE_VERSION_MAJOR=${vnumber%%.*}
  vnumber=${vnumber#$PACKAGE_VERSION_MAJOR}
  vnumber=${vnumber#.}
  PACKAGE_VERSION_MINOR=${vnumber%%.*}
  vnumber=${vnumber#$PACKAGE_VERSION_MINOR}
  vnumber=${vnumber#.}
  PACKAGE_VERSION_MICRO=${vnumber%%.*}
  vnumber=${vnumber#$PACKAGE_VERSION_MICRO}
  vnumber=${vnumber#.}
  PACKAGE_VERSION_NANO=${vnumber%%.*}

  if test -z "$PACKAGE_VERSION_MAJOR"; then
    PACKAGE_VERSION_MAJOR=0
  fi
  if test -z "$PACKAGE_VERSION_MINOR"; then
    PACKAGE_VERSION_MINOR=0
  fi
  if test -z "$PACKAGE_VERSION_MICRO"; then
    PACKAGE_VERSION_MICRO=0
  fi
  if test -z "$PACKAGE_VERSION_NANO"; then
    PACKAGE_VERSION_NANO=0
  fi

  PACKAGE_VERSION_SHORT=${PACKAGE_VERSION_MAJOR}.${PACKAGE_VERSION_MINOR}.${PACKAGE_VERSION_MICRO}
  AC_SUBST(PACKAGE_VERSION_SHORT)
  AC_DEFINE_UNQUOTED([PACKAGE_VERSION_SHORT], ["$PACKAGE_VERSION_SHORT"], [Shortened package version number])

  # Newer automake no longer auto-emits PACKAGE_VERSION into config.h; we rely on
  # it for the About dialog / buildinfo::GetFileZillaVersion, so define it here.
  AC_DEFINE_UNQUOTED([PACKAGE_VERSION], ["$PACKAGE_VERSION"], [Define to the version of this package.])

  AC_SUBST(PACKAGE_VERSION_MAJOR)
  AC_SUBST(PACKAGE_VERSION_MINOR)
  AC_SUBST(PACKAGE_VERSION_MICRO)
  AC_SUBST(PACKAGE_VERSION_NANO)

  # Do the same for the engine version
  vnumber=${ENGINE_VERSION%-*}
  ENGINE_VERSION_MAJOR=${vnumber%%.*}
  vnumber=${vnumber#$ENGINE_VERSION_MAJOR}
  vnumber=${vnumber#.}
  ENGINE_VERSION_MINOR=${vnumber%%.*}
  vnumber=${vnumber#$ENGINE_VERSION_MINOR}
  vnumber=${vnumber#.}
  ENGINE_VERSION_MICRO=${vnumber%%.*}
  vnumber=${vnumber#$ENGINE_VERSION_MICRO}
  vnumber=${vnumber#.}
  ENGINE_VERSION_NANO=${vnumber%%.*}

  if test -z "$ENGINE_VERSION_MAJOR"; then
    ENGINE_VERSION_MAJOR=0
  fi
  if test -z "$ENGINE_VERSION_MINOR"; then
    ENGINE_VERSION_MINOR=0
  fi
  if test -z "$ENGINE_VERSION_MICRO"; then
    ENGINE_VERSION_MICRO=0
  fi
  if test -z "$ENGINE_VERSION_NANO"; then
    ENGINE_VERSION_NANO=0
  fi

  ENGINE_VERSION_SHORT=${ENGINE_VERSION_MAJOR}.${ENGINE_VERSION_MINOR}.${ENGINE_VERSION_MICRO}
  AC_SUBST(ENGINE_VERSION_SHORT)
  AC_DEFINE_UNQUOTED([ENGINE_VERSION_SHORT], ["$ENGINE_VERSION_SHORT"], [Shortened engine version number])

  AC_SUBST(ENGINE_VERSION_MAJOR)
  AC_SUBST(ENGINE_VERSION_MINOR)
  AC_SUBST(ENGINE_VERSION_MICRO)
  AC_SUBST(ENGINE_VERSION_NANO)

  AC_DEFINE_UNQUOTED([ENGINE_VERSION], ["$ENGINE_VERSION"], [Engine version number])
  AC_SUBST(ENGINE_VERSION)

  # Enable DEP and ASLR linker flags
  # --------------------------------

  AX_CHECK_LINK_FLAG([-Wl,--dynamicbase], [AX_APPEND_FLAG([-Wl,--dynamicbase], LDFLAGS)])
  AX_CHECK_LINK_FLAG([-Wl,--nxcompat], [AX_APPEND_FLAG([-Wl,--nxcompat], LDFLAGS)])

  # Set Windows-specific linker flags
  # ---------------------------------
  if test "$windows" = "1"; then
    # We currently require 7 minimum.
    AX_CHECK_LINK_FLAG([-Wl,--major-subsystem-version -Wl,6], [AX_APPEND_FLAG([-Wl,--major-subsystem-version -Wl,6], LDFLAGS)])
    AX_CHECK_LINK_FLAG([-Wl,--minor-subsystem-version -Wl,1], [AX_APPEND_FLAG([-Wl,--minor-subsystem-version -Wl,1], LDFLAGS)])
    AX_CHECK_LINK_FLAG([-Wl,--major-os-version -Wl,6], [AX_APPEND_FLAG([-Wl,--major-os-version -Wl,6], LDFLAGS)])
    AX_CHECK_LINK_FLAG([-Wl,--minor-os-version -Wl,1], [AX_APPEND_FLAG([-Wl,--minor-os-version -Wl,1], LDFLAGS)])

    # Set the Large Address Aware flag on 32bit Windows
    if ! echo $host_cpu | grep "x86_64" > /dev/null 2>&1; then
      AX_CHECK_LINK_FLAG([-Wl,--large-address-aware], [AX_APPEND_FLAG([-Wl,--large-address-aware], LDFLAGS)])
    else
      # Base address >4GB to disable some compatibility mode the kernel uses for old programs
      AX_CHECK_LINK_FLAG([-Wl,--image-base -Wl,0x120000000], [AX_APPEND_FLAG([-Wl,--image-base -Wl,0x120000000], LDFLAGS)])
    fi
  fi

  # Installer creation: permanently disabled.
  # FZConnector deploys as a single signed exe; no NSIS installer is built.
  makensisscript="no"

  # Libidn checks
  # -------------

  # Windows uses AI_IDN from getaddrinfo(); no separate libidn link needed.
  IDN_LIB=
  AC_SUBST(IDN_LIB)

  # Precompiled headers support
  # ---------------------------

  AC_MSG_CHECKING([whether to use precompiled headers])
  use_precomp=""
  AC_ARG_ENABLE(precomp, AS_HELP_STRING([--enable-precomp],[Use precompiled headers]), \
                use_precomp="$enableval")
  if test "x$enable_dependency_tracking" = "xno"; then
    use_precomp="no"
  fi
  if test -z "$use_precomp"; then
    if test "X$GCC" = Xyes; then
      if gcc_version=`$CC -dumpversion` > /dev/null 2>&1; then
        major=`echo $gcc_version | cut -d. -f1`
        minor=`echo $gcc_version | sed "s/@<:@-,a-z,A-Z@:>@.*//" | cut -d. -f2`
        if test -z "$major" || test -z "$minor"; then
          use_precomp=no
        elif test "$major" -ge 4; then
          use_precomp=yes
        else
          use_precomp=no
        fi
      else
        use_precomp=no
      fi
    else
      use_precomp=no
    fi
  fi
  if test "x$use_precomp" = "xyes"; then
    CPPFLAGS="$CPPFLAGS -fpch-preprocess"
    AC_MSG_RESULT([yes])
  else
    AC_MSG_RESULT([no])
  fi

  # pugixml: always builtin in this fork. The vendored sub-build at
  # src/pugixml/ produces libpugixml.la statically linked into fzconnector.
  PUGIXML_LIBS=
  AC_SUBST(PUGIXML_LIBS)

  with_dbus="no"

  # SQLite3
  # -------

  PKG_CHECK_MODULES(LIBSQLITE3, sqlite3 >= 3.7,, [

    AC_CHECK_HEADER(sqlite3.h,,
    [
      AC_MSG_ERROR([sqlite3.h not found which is part of SQLite3.])
    ])

    AC_CHECK_LIB(sqlite3, sqlite3_version, LIBSQLITE3_LIBS="-lsqlite3",
    [
      AC_MSG_ERROR([SQLite3 not found.])
    ])
  ])

  AC_SUBST(LIBSQLITE3_LIBS)
  AC_SUBST(LIBSQLITE3_CFLAGS)

  # Protocol configuration
  AC_ARG_ENABLE(sftp, AS_HELP_STRING([--enable-sftp@<:@=ARG@:>@],[Enable support for SFTP. Default: yes]),
    [
    ],
    [
      enable_sftp="yes"
    ])
  if test "$enable_sftp" != "no"; then
    AC_DEFINE([ENABLE_SFTP], [1], [Define if building with SFTP support.])
  fi

# Output automake conditionals
# ----------------------------

AM_CONDITIONAL(FZ_WINDOWS, test "$windows" = "1")
AM_CONDITIONAL(MAKENSISSCRIPT, [test "$makensisscript" = "yes"])
AM_CONDITIONAL(ENABLE_PRECOMP, test "x$use_precomp" = "xyes")
AM_CONDITIONAL(ENABLE_SFTP, [test "x$enable_sftp" = "xyes"])

# Vendored libfilezilla — runs its own configure with the trimmed-down
# source (no crypto/TLS/networking, no nettle/gnutls/gmp required).
AC_CONFIG_SUBDIRS([src/libfilezilla])

AC_CONFIG_FILES(Makefile src/Makefile src/engine/Makefile src/pugixml/Makefile
src/commonui/Makefile
src/interface/Makefile src/interface/resources/Makefile src/include/Makefile
data/Makefile
src/interface/resources/classic/Makefile
src/interface/resources/cyril/Makefile
src/interface/resources/cyril/16x16/Makefile
src/interface/resources/blukis/Makefile
src/interface/resources/default/Makefile
src/interface/resources/flatzilla/Makefile
src/interface/resources/lone/Makefile
src/interface/resources/minimal/Makefile
src/interface/resources/opencrystal/Makefile
src/interface/resources/sun/Makefile
src/interface/resources/tango/Makefile
src/interface/resources/version.rc)
AC_OUTPUT
