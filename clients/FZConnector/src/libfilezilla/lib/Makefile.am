lib_LTLIBRARIES = libfilezilla.la

libfilezilla_la_SOURCES = \
	aio/aio.cpp \
	aio/reader.cpp \
	aio/writer.cpp \
	buffer.cpp \
	encode.cpp \
	event.cpp \
	event_handler.cpp \
	event_loop.cpp \
	file.cpp \
	local_filesys.cpp \
	mutex.cpp \
	nonowning_buffer.cpp \
	process.cpp \
	recursive_remove.cpp \
	string.cpp \
	thread.cpp \
	thread_pool.cpp \
	time.cpp \
	translate.cpp \
	uri.cpp \
	util.cpp

nobase_include_HEADERS = \
	libfilezilla/aio/aio.hpp \
	libfilezilla/aio/reader.hpp \
	libfilezilla/aio/writer.hpp \
	libfilezilla/apply.hpp \
	libfilezilla/buffer.hpp \
	libfilezilla/encode.hpp \
	libfilezilla/event.hpp \
	libfilezilla/event_handler.hpp \
	libfilezilla/event_loop.hpp \
	libfilezilla/file.hpp \
	libfilezilla/format.hpp \
	libfilezilla/fsresult.hpp \
	libfilezilla/invoker.hpp \
	libfilezilla/libfilezilla.hpp \
	libfilezilla/local_filesys.hpp \
	libfilezilla/logger.hpp \
	libfilezilla/mutex.hpp \
	libfilezilla/nonowning_buffer.hpp \
	libfilezilla/optional.hpp \
	libfilezilla/process.hpp \
	libfilezilla/recursive_remove.hpp \
	libfilezilla/rwmutex.hpp \
	libfilezilla/shared.hpp \
	libfilezilla/string.hpp \
	libfilezilla/thread.hpp \
	libfilezilla/thread_pool.hpp \
	libfilezilla/time.hpp \
	libfilezilla/translate.hpp \
	libfilezilla/uri.hpp \
	libfilezilla/util.hpp \
	libfilezilla/visibility_helper.hpp \
	libfilezilla/private/defs.hpp \
	libfilezilla/private/visibility.hpp \
	libfilezilla/glue/wx.hpp \
	libfilezilla/glue/wxinvoker.hpp

nobase_nodist_include_HEADERS = \
	libfilezilla/version.hpp

libfilezilla_la_LDFLAGS = $(AM_LDFLAGS)
libfilezilla_la_LIBADD = $(libdeps)

dist_noinst_HEADERS = \
	windows/security_descriptor_builder.hpp

if FZ_WINDOWS

libfilezilla_la_SOURCES += \
	windows/dll.cpp \
	windows/registry.cpp \
	windows/security_descriptor_builder.cpp

nobase_include_HEADERS += \
	libfilezilla/glue/dll.hpp \
	libfilezilla/glue/registry.hpp \
	libfilezilla/glue/windows.hpp

windows/libfilezilla_rc.o: $(srcdir)/windows/libfilezilla.rc $(srcdir)/windows/manifest.xml windows/version.rc
	@if [ -f $@~ ]; then rm $@~; fi
	@WINDRES@ --include-dir=windows --include-dir=$(srcdir)/windows $(WINDRESFLAGS) $(srcdir)/windows/libfilezilla.rc -D GNU_WINDRES -D HAS_VERSIONRC $@~ || rm $@~
	@if [ -f $@ ]; then rm $@; fi
	mv $@~ $@
EXTRA_libfilezilla_la_DEPENDENCIES = windows/libfilezilla_rc.o
libfilezilla_la_LDFLAGS += -Wl,windows/libfilezilla_rc.o

endif

libfilezilla_la_CPPFLAGS = $(AM_CPPFLAGS)
libfilezilla_la_CPPFLAGS += -I$(top_builddir)/config
libfilezilla_la_CPPFLAGS += -DBUILDING_LIBFILEZILLA

# Needed for version.hpp in out-of-tree builds
libfilezilla_la_CPPFLAGS += -I. -I$(srcdir)/libfilezilla

libfilezilla_la_CXXFLAGS = $(AM_CXXFLAGS)
libfilezilla_la_CXXFLAGS += -fvisibility=hidden

libfilezilla_la_LDFLAGS += -no-undefined
libfilezilla_la_LDFLAGS += -version-info $(LIBRARY_VERSION)

pkgconfigdir = $(libdir)/pkgconfig
pkgconfig_DATA = libfilezilla.pc

DISTCLEANFILES = libfilezilla.pc windows/version.rc
CLEANFILES = windows/libfilezilla_rc.o

dist_noinst_DATA = windows/libfilezilla.rc windows/manifest.xml
