AUTOMAKE_OPTIONS = subdir-objects

lib_LTLIBRARIES = libfzclient-private.la

libfzclient_private_la_CPPFLAGS = -I$(top_builddir)/config
libfzclient_private_la_CPPFLAGS += -I$(top_srcdir)/src/include
libfzclient_private_la_CPPFLAGS += $(LIBFILEZILLA_CFLAGS)
libfzclient_private_la_CPPFLAGS += $(LIBFZSSH_CFLAGS)
libfzclient_private_la_CPPFLAGS += -DBUILDING_FILEZILLA

libfzclient_private_la_SOURCES = \
		activity_logger.cpp \
		commands.cpp \
		controlsocket.cpp \
		directorycache.cpp \
		directorylisting.cpp \
		engine_context.cpp \
		engine_options.cpp \
		engineprivate.cpp \
		FZConnectorEngine.cpp \
		local_path.cpp \
		logfile_writer.cpp \
		logging.cpp \
		misc.cpp \
		notification.cpp \
		optionsbase.cpp \
		pathcache.cpp \
		posix_chmod.cpp \
		server.cpp \
		serverpath.cpp\
		sizeformatting.cpp \
		version.cpp \
		xmlutils.cpp \
		connector/connector_socket.cpp

noinst_HEADERS = \
		controlsocket.h \
		directorycache.h \
		engineprivate.h \
		fzconnector.h \
		logging_private.h \
		pathcache.h \
		connector/pipe_message_accumulator.h \
		connector/pipe_message_limits.h \
		connector/pipe_client.h \
		connector/connector_socket.h \
		connector/protocol.h

libfzclient_private_la_SOURCES += ../pugixml/pugixml.cpp

libfzclient_private_la_CXXFLAGS = -fvisibility=hidden
libfzclient_private_la_LDFLAGS = -no-undefined -release $(ENGINE_VERSION_MAJOR).$(ENGINE_VERSION_MINOR).$(ENGINE_VERSION_MICRO)
libfzclient_private_la_LDFLAGS += $(LIBFZSSH_LIBS) $(LIBFILEZILLA_LIBS)
libfzclient_private_la_LDFLAGS += $(IDN_LIB)

CLEANFILES = fzconnector.h.gch
DISTCLEANFILES = ./$(DEPDIR)/fzconnector.Po

if ENABLE_PRECOMP

BUILT_SOURCES = fzconnector.h.gch

-include ./$(DEPDIR)/fzconnector.Po

fzconnector.h.gch: fzconnector.h
	if $(CXX) $(DEFS) $(DEFAULT_INCLUDES) $(INCLUDES) $(libfzclient_private_la_CPPFLAGS) $(CPPFLAGS) $(libfzclient_private_la_CXXFLAGS) $(CXXFLAGS) -MT $@ -MD -MP -MF "$(DEPDIR)/fzconnector.Tpo" -c -o $@ $<; \
	then mv -f "$(DEPDIR)/fzconnector.Tpo" "$(DEPDIR)/fzconnector.Po"; else rm -f "$(DEPDIR)/fzconnector.Tpo"; exit 1; fi

endif

