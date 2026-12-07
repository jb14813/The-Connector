AUTOMAKE_OPTIONS = subdir-objects

lib_LTLIBRARIES = libfzclient-commonui-private.la

libfzclient_commonui_private_la_CPPFLAGS = -I$(top_builddir)/config
libfzclient_commonui_private_la_CPPFLAGS += $(LIBFILEZILLA_CFLAGS)
libfzclient_commonui_private_la_CPPFLAGS += $(LIBFZSSH_CFLAGS)
libfzclient_commonui_private_la_CPPFLAGS += -DBUILDING_FZ_COMMONUI

libfzclient_commonui_private_la_CXXFLAGS = -fvisibility=hidden
libfzclient_commonui_private_la_LDFLAGS = -no-undefined -release $(PACKAGE_VERSION_MAJOR).$(PACKAGE_VERSION_MINOR).$(PACKAGE_VERSION_MICRO)
libfzclient_commonui_private_la_LDFLAGS += ../engine/libfzclient-private.la $(LIBFILEZILLA_LIBS) $(PUGIXML_LIBS) $(LIBFZSSH_LIBS)

libfzclient_commonui_private_la_DEPENDENCIES = ../engine/libfzclient-private.la

libfzclient_commonui_private_la_SOURCES = \
	buildinfo.cpp \
	chmod_data.cpp \
	file_utils.cpp \
	filter.cpp \
	fz_paths.cpp \
	ipcmutex.cpp \
	local_recursive_operation.cpp \
	login_manager.cpp \
	misc.cpp \
	remote_recursive_operation.cpp \
	options.cpp \
	site.cpp \
	xml_file.cpp \
	xmlfunctions.cpp

noinst_HEADERS = \
	buildinfo.h \
	chmod_data.h \
	file_utils.h \
	filter.h \
	fz_paths.h \
	ipcmutex.h \
	local_recursive_operation.h \
	login_manager.h \
	misc.h \
	options.h \
	recursive_operation.h \
	remote_recursive_operation.h \
	site.h \
	site_color.h \
	visibility.h \
	xml_file.h \
	xmlfunctions.h

if FZ_WINDOWS
libfzclient_commonui_private_la_LDFLAGS += -lole32 -Wl,-luuid
endif
