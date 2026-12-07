#include "fzconnector.h"
#include "bookmarks_panel.h"

#include <wx/artprov.h>
#include <wx/cursor.h>
#include <wx/gdicmn.h>
#include <wx/imaglist.h>
#include <wx/listctrl.h>
#include <wx/menu.h>
#include <wx/settings.h>
#include <wx/sizer.h>
#include <wx/stattext.h>
#include <wx/textdlg.h>

#include <algorithm>

namespace {
// Menu IDs live well outside the XRCID range that the rest of the app
// uses so a stray event won't collide with a file/tree context menu.
enum {
	ID_BOOKMARK_RENAME = wxID_HIGHEST + 2100,
	ID_BOOKMARK_DELETE,
	ID_BOOKMARK_MOVE_UP,
	ID_BOOKMARK_MOVE_DOWN,
};

// Visible thickness of the drag sash, in DIPs. Matches the ballpark
// used by FZConnector's CSplitterWindowEx sashes closely enough that the
// two feel of a piece.
constexpr int kSashWidth = 5;

// Clamp for sash-driven resize so the user can't drag the panel to
// zero (which would hide the sash itself and make it unrecoverable)
// or wide enough to crowd out the main content.
constexpr int kMinPanelWidth = 120;
constexpr int kMaxPanelWidth = 800;
}

BEGIN_EVENT_TABLE(CBookmarkPanel, wxPanel)
EVT_LIST_ITEM_ACTIVATED(wxID_ANY, CBookmarkPanel::OnItemActivated)
EVT_MENU(ID_BOOKMARK_RENAME, CBookmarkPanel::OnMenuRename)
EVT_MENU(ID_BOOKMARK_DELETE, CBookmarkPanel::OnMenuDelete)
EVT_MENU(ID_BOOKMARK_MOVE_UP, CBookmarkPanel::OnMenuMoveUp)
EVT_MENU(ID_BOOKMARK_MOVE_DOWN, CBookmarkPanel::OnMenuMoveDown)
END_EVENT_TABLE()

CBookmarkPanel::CBookmarkPanel(wxWindow* parent, CBookmarksStore& store,
	Navigate navigate, SashSide sash_side, WidthChanged on_width_changed)
	: wxPanel(parent, wxID_ANY)
	, store_(store)
	, navigate_(std::move(navigate))
	, on_width_changed_(std::move(on_width_changed))
	, sash_side_(sash_side)
{
	auto* outer = new wxBoxSizer(wxHORIZONTAL);

	// Content column: header label on top, list filling the rest.
	auto* content = new wxBoxSizer(wxVERTICAL);
	wxString const label = store_.GetKind() == CBookmarksStore::Kind::Local
		? _("Local Bookmarks")
		: _("Remote Bookmarks");
	content->Add(new wxStaticText(this, wxID_ANY, label),
		0, wxEXPAND | wxALL, 4);

	list_ = new wxListCtrl(this, wxID_ANY, wxDefaultPosition, wxDefaultSize,
		wxLC_REPORT | wxLC_SINGLE_SEL | wxLC_NO_HEADER);
	list_->InsertColumn(0, wxString(), wxLIST_FORMAT_LEFT, 200);

	// Folder glyph at image index 0, shared by every row since all
	// bookmarks point at directories. wxART_FOLDER gives the platform-
	// native style; the list takes ownership of the image list via
	// AssignImageList.
	auto* images = new wxImageList(16, 16, true);
	images->Add(wxArtProvider::GetBitmap(wxART_FOLDER, wxART_LIST, wxSize(16, 16)));
	list_->AssignImageList(images, wxIMAGE_LIST_SMALL);

	content->Add(list_, 1, wxEXPAND | wxLEFT | wxRIGHT | wxBOTTOM, 4);

	// Drag sash. Plain wxWindow with a background matching the system
	// frame colour so it reads as part of the window chrome rather than
	// as a clickable UI element.
	sash_ = new wxWindow(this, wxID_ANY, wxDefaultPosition,
		wxSize(kSashWidth, -1));
	sash_->SetBackgroundColour(
		wxSystemSettings::GetColour(wxSYS_COLOUR_3DFACE));
	sash_->SetCursor(wxCursor(wxCURSOR_SIZEWE));
	sash_->Bind(wxEVT_LEFT_DOWN, &CBookmarkPanel::OnSashMouseDown, this);
	sash_->Bind(wxEVT_LEFT_UP, &CBookmarkPanel::OnSashMouseUp, this);
	sash_->Bind(wxEVT_MOTION, &CBookmarkPanel::OnSashMouseMove, this);
	sash_->Bind(wxEVT_MOUSE_CAPTURE_LOST,
		&CBookmarkPanel::OnSashCaptureLost, this);

	// Arrange content + sash left/right based on which edge of the
	// frame this panel docks against.
	if (sash_side_ == SashSide::Left) {
		outer->Add(sash_, 0, wxEXPAND);
		outer->Add(content, 1, wxEXPAND);
	}
	else {
		outer->Add(content, 1, wxEXPAND);
		outer->Add(sash_, 0, wxEXPAND);
	}

	// Bound on list_ directly: EVT_CHAR_HOOK on the panel wouldn't fire
	// because the child list has keyboard focus, and a child-keypress
	// event doesn't walk back up to the panel's static event table.
	list_->Bind(wxEVT_CHAR_HOOK, &CBookmarkPanel::OnCharHook, this);
	list_->Bind(wxEVT_CONTEXT_MENU, &CBookmarkPanel::OnContextMenu, this);
	list_->Bind(wxEVT_MOTION, &CBookmarkPanel::OnMouseMotion, this);
	list_->Bind(wxEVT_SIZE, &CBookmarkPanel::OnListSize, this);

	SetSizer(outer);

	ReloadList();
}

void CBookmarkPanel::ReloadList()
{
	if (!list_) {
		return;
	}
	list_->DeleteAllItems();
	auto const& items = store_.List();
	for (size_t i = 0; i < items.size(); ++i) {
		list_->InsertItem(static_cast<long>(i), items[i].name, 0);
	}
	// Force tooltip recompute on the next mouse motion.
	hover_idx_ = -2;
}

void CBookmarkPanel::OnItemActivated(wxListEvent& event)
{
	if (!navigate_) {
		return;
	}
	long const idx = event.GetIndex();
	if (idx < 0 || static_cast<size_t>(idx) >= store_.Count()) {
		return;
	}
	navigate_(store_.List()[static_cast<size_t>(idx)].path);
}

void CBookmarkPanel::OnCharHook(wxKeyEvent& event)
{
	int const code = event.GetKeyCode();
	wxChar const uni = event.GetUnicodeKey();
	long const idx = GetSelectedIndex();

	if (code == WXK_F2) {
		if (idx >= 0) {
			DoRename(idx);
		}
		return;
	}
	if (code == WXK_DELETE || code == WXK_NUMPAD_DELETE) {
		if (idx >= 0) {
			DoDelete(idx);
		}
		return;
	}
	if (uni == L'+' || code == WXK_NUMPAD_ADD) {
		if (idx >= 0) {
			DoMoveUp(idx);
		}
		return;
	}
	if (uni == L'-' || code == WXK_NUMPAD_SUBTRACT) {
		if (idx >= 0) {
			DoMoveDown(idx);
		}
		return;
	}
	event.Skip();
}

void CBookmarkPanel::OnContextMenu(wxContextMenuEvent&)
{
	long const idx = GetSelectedIndex();
	size_t const count = store_.Count();

	wxMenu menu;
	menu.Append(ID_BOOKMARK_RENAME, _("&Rename\tF2"));
	menu.Append(ID_BOOKMARK_DELETE, _("&Delete\tDel"));
	menu.AppendSeparator();
	menu.Append(ID_BOOKMARK_MOVE_UP, _("Move &up\t+"));
	menu.Append(ID_BOOKMARK_MOVE_DOWN, _("Move &down\t-"));

	menu.Enable(ID_BOOKMARK_RENAME, idx >= 0);
	menu.Enable(ID_BOOKMARK_DELETE, idx >= 0);
	menu.Enable(ID_BOOKMARK_MOVE_UP, idx > 0);
	menu.Enable(ID_BOOKMARK_MOVE_DOWN, idx >= 0 && static_cast<size_t>(idx) + 1 < count);

	PopupMenu(&menu);
}

void CBookmarkPanel::OnMouseMotion(wxMouseEvent& event)
{
	event.Skip();
	if (!list_) {
		return;
	}
	int flags = 0;
	long const idx = list_->HitTest(event.GetPosition(), flags);
	if (idx == hover_idx_) {
		return;
	}
	hover_idx_ = idx;
	if (idx >= 0 && static_cast<size_t>(idx) < store_.Count()) {
		list_->SetToolTip(store_.List()[static_cast<size_t>(idx)].path);
	}
	else {
		list_->UnsetToolTip();
	}
}

void CBookmarkPanel::OnListSize(wxSizeEvent& event)
{
	event.Skip();
	if (list_) {
		// Only column: stretch to the list's viewport so long names
		// aren't truncated when the panel widens.
		list_->SetColumnWidth(0, list_->GetClientSize().GetWidth());
	}
}

void CBookmarkPanel::OnSashMouseDown(wxMouseEvent&)
{
	if (!sash_) {
		return;
	}
	sash_->CaptureMouse();
	// Screen coordinates make the delta computation robust to the sash
	// itself moving under the cursor as the panel resizes.
	drag_start_mouse_x_ = wxGetMousePosition().x;
	drag_start_width_ = GetSize().x;
}

void CBookmarkPanel::OnSashMouseMove(wxMouseEvent& event)
{
	event.Skip();
	if (!sash_ || !sash_->HasCapture()) {
		return;
	}
	int const dx = wxGetMousePosition().x - drag_start_mouse_x_;
	// Right-edge sash: dragging right grows the panel. Left-edge sash
	// (remote panel): dragging right shrinks it.
	int new_width = (sash_side_ == SashSide::Right)
		? drag_start_width_ + dx
		: drag_start_width_ - dx;
	new_width = std::max(kMinPanelWidth, std::min(new_width, kMaxPanelWidth));
	SetMinSize(wxSize(new_width, -1));
	if (wxWindow* parent = GetParent()) {
		parent->Layout();
	}
}

void CBookmarkPanel::OnSashMouseUp(wxMouseEvent&)
{
	if (sash_ && sash_->HasCapture()) {
		sash_->ReleaseMouse();
	}
	// Fire width-changed only on drag release, not on every motion
	// event — persisting on each pixel would hammer the options XML.
	if (on_width_changed_) {
		int const width = GetMinSize().x;
		if (width > 0 && width != drag_start_width_) {
			on_width_changed_(width);
		}
	}
}

void CBookmarkPanel::OnSashCaptureLost(wxMouseCaptureLostEvent&)
{
	// wxWidgets reclaims the mouse capture on its own; nothing to undo.
}

void CBookmarkPanel::OnMenuRename(wxCommandEvent&)
{
	DoRename(GetSelectedIndex());
}

void CBookmarkPanel::OnMenuDelete(wxCommandEvent&)
{
	DoDelete(GetSelectedIndex());
}

void CBookmarkPanel::OnMenuMoveUp(wxCommandEvent&)
{
	DoMoveUp(GetSelectedIndex());
}

void CBookmarkPanel::OnMenuMoveDown(wxCommandEvent&)
{
	DoMoveDown(GetSelectedIndex());
}

long CBookmarkPanel::GetSelectedIndex() const
{
	if (!list_) {
		return -1;
	}
	return list_->GetNextItem(-1, wxLIST_NEXT_ALL, wxLIST_STATE_SELECTED);
}

void CBookmarkPanel::DoRename(long idx)
{
	if (idx < 0 || static_cast<size_t>(idx) >= store_.Count()) {
		return;
	}
	std::wstring const current = store_.List()[static_cast<size_t>(idx)].name;
	wxTextEntryDialog dlg(this, _("Enter new name for this bookmark:"),
		_("Rename bookmark"), current);
	if (dlg.ShowModal() != wxID_OK) {
		return;
	}
	std::wstring newname = dlg.GetValue().ToStdWstring();
	if (newname.empty() || newname == current) {
		return;
	}
	store_.Rename(static_cast<size_t>(idx), std::move(newname));
	ReloadList();
	SelectIndex(idx);
}

void CBookmarkPanel::DoDelete(long idx)
{
	if (idx < 0 || static_cast<size_t>(idx) >= store_.Count()) {
		return;
	}
	store_.Remove(static_cast<size_t>(idx));
	ReloadList();
	long const count = static_cast<long>(store_.Count());
	if (count > 0) {
		SelectIndex(std::min<long>(idx, count - 1));
	}
}

void CBookmarkPanel::DoMoveUp(long idx)
{
	if (idx <= 0 || static_cast<size_t>(idx) >= store_.Count()) {
		return;
	}
	size_t const newidx = store_.MoveUp(static_cast<size_t>(idx));
	ReloadList();
	SelectIndex(static_cast<long>(newidx));
}

void CBookmarkPanel::DoMoveDown(long idx)
{
	if (idx < 0 || static_cast<size_t>(idx) >= store_.Count()) {
		return;
	}
	size_t const newidx = store_.MoveDown(static_cast<size_t>(idx));
	ReloadList();
	SelectIndex(static_cast<long>(newidx));
}

void CBookmarkPanel::SelectIndex(long idx)
{
	if (!list_ || idx < 0 || idx >= list_->GetItemCount()) {
		return;
	}
	list_->SetItemState(idx,
		wxLIST_STATE_SELECTED | wxLIST_STATE_FOCUSED,
		wxLIST_STATE_SELECTED | wxLIST_STATE_FOCUSED);
	list_->EnsureVisible(idx);
}
