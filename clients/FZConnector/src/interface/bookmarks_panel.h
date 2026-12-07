#ifndef FILEZILLA_INTERFACE_BOOKMARKS_PANEL_HEADER
#define FILEZILLA_INTERFACE_BOOKMARKS_PANEL_HEADER

#include "bookmarks_store.h"

#include <wx/panel.h>

#include <functional>

class wxListCtrl;
class wxListEvent;
class wxKeyEvent;
class wxContextMenuEvent;
class wxMouseEvent;
class wxSizeEvent;

// UI side-panel showing the entries in a CBookmarksStore. A header label
// names the pane ("Local Bookmarks" / "Remote Bookmarks"); below it a
// chrome-free list renders the bookmark names and surfaces the full
// path as a tooltip on hover. A thin sash runs along the edge that
// faces the main splitter — dragging it resizes the panel the same way
// the rest of FZConnector's splitter sashes do. Double-click activates
// the navigate callback; F2 renames, Del removes, +/- reorder, right-
// click exposes the same actions for mouse users.
class CBookmarkPanel final : public wxPanel
{
public:
	// Which edge of the panel carries the drag sash. Local panels sit on
	// the left of the frame and should drag from their right edge;
	// remote panels sit on the right and drag from their left edge.
	enum class SashSide { Right, Left };

	using Navigate = std::function<void(std::wstring const& path)>;
	// Fired at the end of a sash drag when the panel's width has
	// actually changed. Mainfrm wires this to COptions so the new
	// width persists across restarts.
	using WidthChanged = std::function<void(int width)>;

	CBookmarkPanel(wxWindow* parent, CBookmarksStore& store, Navigate navigate,
		SashSide sash_side, WidthChanged on_width_changed = {});

	// Rebuild the list from the store. Call after Add/Remove/Rename/
	// MoveUp/MoveDown operations on the store.
	void ReloadList();

private:
	void OnItemActivated(wxListEvent& event);
	void OnCharHook(wxKeyEvent& event);
	void OnContextMenu(wxContextMenuEvent& event);
	void OnMouseMotion(wxMouseEvent& event);
	void OnListSize(wxSizeEvent& event);
	void OnMenuRename(wxCommandEvent&);
	void OnMenuDelete(wxCommandEvent&);
	void OnMenuMoveUp(wxCommandEvent&);
	void OnMenuMoveDown(wxCommandEvent&);

	void OnSashMouseDown(wxMouseEvent& event);
	void OnSashMouseMove(wxMouseEvent& event);
	void OnSashMouseUp(wxMouseEvent& event);
	void OnSashCaptureLost(wxMouseCaptureLostEvent& event);

	long GetSelectedIndex() const;
	void DoRename(long idx);
	void DoDelete(long idx);
	void DoMoveUp(long idx);
	void DoMoveDown(long idx);
	void SelectIndex(long idx);

	CBookmarksStore& store_;
	Navigate navigate_;
	WidthChanged on_width_changed_;
	wxListCtrl* list_{};
	wxWindow* sash_{};
	SashSide const sash_side_;
	// Mouse-drag bookkeeping. drag_start_mouse_x_ is in screen
	// coordinates so it stays valid even if the cursor leaves the sash.
	int drag_start_mouse_x_{0};
	int drag_start_width_{0};
	// -2 == not yet initialized; -1 == mouse over empty area. Tracking
	// this lets the motion handler update the tooltip only when the
	// hovered row actually changes (tooltips flicker otherwise).
	long hover_idx_{-2};

	DECLARE_EVENT_TABLE()
};

#endif
