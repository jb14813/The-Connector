#include "fzconnector.h"
#include "dropsource.h"

DropSource::DropSource(wxWindow *win)
	: wxDropSource(win)
{
}

DropSource::~DropSource()
{
}

wxDragResult DropSource::DoFileDragDrop(int flags)
{
	return DoDragDrop(flags);
}

