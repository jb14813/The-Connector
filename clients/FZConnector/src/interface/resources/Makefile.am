SUBDIRS = blukis classic cyril default flatzilla lone minimal opencrystal sun tango

CLEANFILES = fzconnector.o

resourcesdir = $(pkgdatadir)/resources
dist_resources_DATA = \
	defaultfilters.xml \
	finished.wav

resources16dir = $(pkgdatadir)/resources/16x16
dist_resources16_DATA = \
	16x16/filezilla.png \
	16x16/throbber.gif \
	16x16/unknown.png

resources20dir = $(pkgdatadir)/resources/20x20
dist_resources20_DATA = 20x20/unknown.png

resources24dir = $(pkgdatadir)/resources/24x24
dist_resources24_DATA = 24x24/unknown.png

resources32dir = $(pkgdatadir)/resources/32x32
dist_resources32_DATA = 32x32/filezilla.png

resources48dir = $(pkgdatadir)/resources/48x48
dist_resources48_DATA = 48x48/filezilla.png

resources480dir = $(pkgdatadir)/resources/480x480
dist_resources480_DATA = 480x480/filezilla.png

nodist_noinst_DATA = fzconnector.o

fzconnector.o: $(srcdir)/fzconnector.rc $(srcdir)/windows_manifest.xml version.rc
	@if [ -f $@~ ]; then rm $@~; fi
	@WINDRES@ --use-temp-file --include-dir=. --include-dir=$(srcdir) $(srcdir)/fzconnector.rc -D GNU_WINDRES -D HAS_VERSIONRC $@~ || rm $@~
	@if [ -f $@ ]; then rm $@; fi
	mv $@~ $@

dist_noinst_DATA = \
	fzconnector.rc \
	FileZilla.ico \
	version.rc.in \
	windows_manifest.xml

pixmapsdir = $(datadir)/pixmaps
pixmaps_DATA = 48x48/filezilla.png

hicolorapps16dir = $(datadir)/icons/hicolor/16x16/apps
hicolorapps16_DATA = 16x16/filezilla.png
hicolorapps32dir = $(datadir)/icons/hicolor/32x32/apps
hicolorapps32_DATA = 32x32/filezilla.png
hicolorapps48dir = $(datadir)/icons/hicolor/48x48/apps
hicolorapps48_DATA = 48x48/filezilla.png
hicolorapps480dir = $(datadir)/icons/hicolor/480x480/apps
hicolorapps480_DATA = 480x480/filezilla.png

scalabledir = $(datadir)/icons/hicolor/scalable/apps
dist_scalable_DATA = filezilla.svg
