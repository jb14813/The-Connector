SUBDIRS = resources .
#########################################################################
# APPLICATION SECTION
#########################################################################
# this is the program that gets installed.  it's name is used for all
# of the other Makefile.am variables

AUTOMAKE_OPTIONS = subdir-objects

bin_PROGRAMS = fzconnector

fzconnector_DEPENDENCIES =

# the application source, library search path, and link libraries
fzconnector_SOURCES = \
		../engine/connector/pipe_client.cpp \
		asyncrequestqueue.cpp \
		aui_notebook_ex.cpp \
		bookmarks_panel.cpp \
		bookmarks_store.cpp \
		buildinfo.cpp \
		chmoddialog.cpp \
		cmdline.cpp \
		commandqueue.cpp \
		conditionaldialog.cpp \
		context_control.cpp \
		customheightlistctrl.cpp \
		defaultfileexistsdlg.cpp \
		dialogex.cpp \
		dndobjects.cpp \
		dragdropmanager.cpp \
		dropsource.cpp \
		drop_target_ex.cpp \
		edithandler.cpp \
		encoding_converter.cpp \
		fileexistsdlg.cpp \
		filelistctrl.cpp \
		filelist_statusbar.cpp \
		FZConnector.cpp \
		filter_manager.cpp \
		filter_conditions_dialog.cpp \
		filteredit.cpp \
		file_utils.cpp \
		graphics.cpp \
		infotext.cpp \
		inputdialog.cpp \
		led.cpp \
		listctrlex.cpp \
		listingcomparison.cpp \
		list_search_panel.cpp \
		local_recursive_operation.cpp \
		LocalListView.cpp \
		LocalTreeView.cpp \
		loginmanager.cpp \
		Mainfrm.cpp \
		menu_bar.cpp \
		msgbox.cpp \
		Options.cpp \
		option_change_event_handler.cpp \
		power_management.cpp \
		queue.cpp \
		queue_storage.cpp \
		QueueView.cpp \
		queueview_failed.cpp \
		queueview_successful.cpp \
		recursive_operation_status.cpp \
		remote_recursive_operation.cpp \
		RemoteListView.cpp \
		RemoteTreeView.cpp \
		settings/optionspage.cpp \
		settings/optionspage_dateformatting.cpp \
		settings/optionspage_edit.cpp \
		settings/optionspage_filelists.cpp \
		settings/optionspage_interface.cpp \
		settings/optionspage_sizeformatting.cpp \
		settings/optionspage_themes.cpp \
		settings/optionspage_transfer.cpp \
		settings/settingsdialog.cpp \
		splitter.cpp \
		state.cpp \
		statusbar.cpp \
		statuslinectrl.cpp \
		StatusView.cpp \
		systemimagelist.cpp \
		textctrlex.cpp \
		themeprovider.cpp \
		timeformatting.cpp \
		toolbar.cpp \
		treectrlex.cpp \
		view.cpp \
		viewheader.cpp \
		volume_enumerator.cpp \
		window_state_manager.cpp \
		wrapengine.cpp \
		wxext/spinctrlex.cpp \
		wxfilesystem_blob_handler.cpp \
		xmlfunctions.cpp

noinst_HEADERS = \
		asyncrequestqueue.h \
		aui_notebook_ex.h \
		bookmarks_panel.h \
		bookmarks_store.h \
		buildinfo.h \
		chmoddialog.h \
		cmdline.h \
		commandqueue.h \
		connector_callback_gate.h \
		conditionaldialog.h \
		context_control.h \
		customheightlistctrl.h \
		defaultfileexistsdlg.h \
		dialogex.h \
		dndobjects.h \
		dragdropmanager.h \
		dropsource.h \
		drop_target_ex.h \
		edithandler.h \
		encoding_converter.h \
		fileexistsdlg.h \
		filelistctrl.h \
		filelist_statusbar.h \
		fzconnector.h \
		fzconnectorapp.h \
		filter_manager.h \
		filter_conditions_dialog.h \
		filteredit.h \
		file_utils.h \
		graphics.h \
		infotext.h \
		inputdialog.h \
		led.h \
		listctrlex.h \
		listingcomparison.h \
		list_search_panel.h \
		local_recursive_operation.h \
		LocalListView.h \
		LocalTreeView.h \
		loginmanager.h \
		Mainfrm.h \
		menu_bar.h \
		msgbox.h \
		Options.h \
		option_change_event_handler.h \
		power_management.h \
		queue.h \
		queue_storage.h \
		QueueView.h \
		queueview_failed.h \
		queueview_successful.h \
		recursive_operation_status.h \
		remote_recursive_operation.h \
		RemoteListView.h \
		RemoteTreeView.h \
		settings/optionspage.h \
		settings/optionspage_dateformatting.h \
		settings/optionspage_edit.h \
		settings/optionspage_filelists.h \
		settings/optionspage_interface.h \
		settings/optionspage_sizeformatting.h \
		settings/optionspage_themes.h \
		settings/optionspage_transfer.h \
		settings/settingsdialog.h \
		splitter.h \
		state.h \
		statuslinectrl.h \
		statusbar.h \
		StatusView.h \
		systemimagelist.h \
		textctrlex.h \
		themeprovider.h \
		timeformatting.h \
		toolbar.h \
		treectrlex.h \
		view.h \
		viewheader.h \
		volume_enumerator.h \
		window_state_manager.h \
		wrapengine.h \
		wxext/spinctrlex.h \
		wxfilesystem_blob_handler.h \
		xmlfunctions.h \
		xrc_helper.h

RESOURCEFILE = resources/fzconnector.o

fzconnector_DEPENDENCIES += ../commonui/libfzclient-commonui-private.la ../engine/libfzclient-private.la

fzconnector_CPPFLAGS = -I$(top_builddir)/config
fzconnector_CPPFLAGS += $(LIBFILEZILLA_CFLAGS)
fzconnector_CPPFLAGS += $(LIBFZSSH_CFLAGS)
fzconnector_CPPFLAGS += $(WX_CPPFLAGS)
fzconnector_CXXFLAGS = $(WX_CXXFLAGS_ONLY)
fzconnector_CFLAGS = $(WX_CFLAGS_ONLY)

fzconnector_LDFLAGS = ../commonui/libfzclient-commonui-private.la ../engine/libfzclient-private.la $(LIBFZSSH_LIBS) $(LIBFILEZILLA_LIBS)

fzconnector_LDFLAGS += $(WX_LIBS)
fzconnector_LDFLAGS += $(RESOURCEFILE)

fzconnector_CPPFLAGS += $(LIBSQLITE3_CFLAGS)
fzconnector_LDFLAGS += $(LIBSQLITE3_LIBS)

if FZ_WINDOWS
# -mwindows links as a GUI subsystem executable so Windows doesn't spawn
# a console window alongside filezilla.exe. Without it, the binary is
# built as a console-subsystem exe and closing the console window kills
# the process.
fzconnector_LDFLAGS += -mwindows
fzconnector_LDFLAGS += -lnormaliz -lole32 -luuid -lnetapi32 -lmpr -lpowrprof -lws2_32 -lshlwapi
endif

if FZ_WINDOWS
fzconnector_DEPENDENCIES += resources/fzconnector.o
endif

CLEANFILES = fzconnector.h.gch
DISTCLEANFILES = ./$(DEPDIR)/fzconnector.Po
if ENABLE_PRECOMP

BUILT_SOURCES = fzconnector.h.gch

-include ./$(DEPDIR)/fzconnector.Po

fzconnector.h.gch: fzconnector.h
	if $(CXX) $(DEFS) $(DEFAULT_INCLUDES) $(INCLUDES) $(fzconnector_CPPFLAGS) $(CPPFLAGS) $(fzconnector_CXXFLAGS) $(CXXFLAGS) -MT $@ -MD -MP -MF "$(DEPDIR)/fzconnector.Tpo" -c -o "$@" $<; \
	then mv -f "$(DEPDIR)/fzconnector.Tpo" "$(DEPDIR)/fzconnector.Po"; else rm -f "$(DEPDIR)/fzconnector.Tpo"; exit 1; fi

endif

