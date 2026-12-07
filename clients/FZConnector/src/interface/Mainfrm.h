#ifndef FILEZILLA_INTERFACE_MAINFRM_HEADER
#define FILEZILLA_INTERFACE_MAINFRM_HEADER

#include "statusbar.h"
#include "bookmarks_store.h"
#include "../include/engine_context.h"
#include "../include/notification.h"

#include <wx/timer.h>

#include <wx/taskbar.h>

#include <list>
#include <set>

class CAsyncRequestQueue;
class CContextControl;
class CEditHandler;
class CMainFrameStateEventHandler;
class CMenuBar;
class COptions;
class CQueue;
class CQueueView;
class Site;
class CSplitterWindowEx;
class CStatusView;
class CState;
class CToolBar;
class CWindowStateManager;
class KeyfilePasswordManager;
class login_manager;
class TimeFormatter;

class CMainFrame final : public wxNavigationEnabled<wxFrame>, public COptionChangeEventHandler
{
	friend class CMainFrameStateEventHandler;
public:
	CMainFrame(COptions& options);
	virtual ~CMainFrame();

	CStatusView* GetStatusView() { return m_pStatusView; }
	CQueueView* GetQueue() { return m_pQueueView; }
	COptions& GetOptions() { return options_; }
	CEditHandler* GetEditHandler() { return edit_handler_.get(); }

	// Window size and position as well as pane sizes
	void RememberSplitterPositions();
	bool RestoreSplitterPositions();
	void SetDefaultSplitterPositions();

	void CheckChangedSettings();

	void ConnectNavigationHandler(wxEvtHandler* handler);

	wxStatusBar* GetStatusBar() const { return m_pStatusBar; }

	void ProcessCommandLine();
	void ConnectorAutoConnect();

	void PostInitialize();

	// Called on the UI thread when the Connector pipe delivers an open_session
	// message. Updates the current state's site to carry the device name (so
	// the window title reads the tail number) and retargets the local pane to
	// the supplied directory if non-empty.
	void OnConnectorSessionOpened(std::wstring const& deviceName, std::wstring const& localDir);

	// Called on the UI thread when TheConnector broadcasts remote_state_changed
	// — an unsolicited signal that the remote filesystem was mutated outside
	// of an FZ-initiated request (typically implicit mkdir during upload).
	// `path` is the deepest directory whose contents changed. Every CState
	// whose remote pane is currently at `path` OR an ancestor gets a
	// LIST_FLAG_REFRESH re-list queued. Signals within kConnectorRefreshDebounceMs
	// are coalesced so a bulk upload doesn't thrash the pane.
	void OnConnectorRemoteStateChanged(std::wstring const& path);

	CContextControl* GetContextControl() { return m_pContextControl; }

	bool ConnectToSite(Site & data, CServerPath const& remoteDir = CServerPath(), CState* pState = nullptr);

	CFZConnectorEngineContext& GetEngineContext() { return m_engineContext; }
	void OnEngineEvent(CFZConnectorEngine* engine);

	TimeFormatter & GetTimeFormatter() const { return *time_formatter_; }
	login_manager & GetLoginManager() const { return *login_manager_; }
	KeyfilePasswordManager & GetKeyfilePasswordManager() const { return *keyfilePasswordManager_; }

private:
	void UpdateLayout();
	void FixTabOrder();

	bool CloseDialogsAndQuit(wxCloseEvent &event);
	void CreateMenus();
	bool CreateMainToolBar();

	void FocusNextEnabled(std::list<wxWindow*>& windowOrder, std::list<wxWindow*>::iterator iter, bool skipFirst, bool forward);

	COptions & options_;

	CFZConnectorEngineContext m_engineContext;

	// Pane-shortcut bookmarks. Stores are flat (name, path) lists
	// persisted to settings.xml; panels are wxPanel side-drawers that
	// extend the frame horizontally when the user toggles them open
	// from the View menu.
	CBookmarksStore m_local_bookmarks_;
	CBookmarksStore m_remote_bookmarks_;
	class CBookmarkPanel* m_pLocalBookmarkPanel{};
	class CBookmarkPanel* m_pRemoteBookmarkPanel{};
	static constexpr int kBookmarkPanelWidth = 250;

	void ToggleBookmarkPanel(bool local, bool show, bool resize_frame = true);
	void OnNavigateLocalBookmark(std::wstring const& path);
	void OnNavigateRemoteBookmark(std::wstring const& path);

public:
	// Called by view context-menu handlers ("Save as bookmark"). Prompts
	// the user for a display name (default = path basename), adds the
	// entry to the appropriate store, and refreshes the panel's list
	// control if it's currently visible. Silently no-ops on empty path,
	// duplicate path, or kMaxBookmarks overflow.
	void AddLocalBookmark(std::wstring const& path);
	void AddRemoteBookmark(std::wstring const& path);
private:

	CStatusBar* m_pStatusBar{};
	CMenuBar* m_pMenuBar{};
	CToolBar* m_pToolBar{};

	CSplitterWindowEx* m_pTopSplitter{}; // If log position is 0, splits message log from rest of panes
	CSplitterWindowEx* m_pBottomSplitter{}; // Top contains view splitter, bottom queue (or queuelog splitter if in position 1)
	CSplitterWindowEx* m_pQueueLogSplitter{};

	CContextControl* m_pContextControl{};

	CStatusView* m_pStatusView{};
	CQueueView* m_pQueueView{};

	// remote_state_changed debounce state. Signals from TheConnector arrive
	// on the pipe reader thread, get marshalled here, and accumulate until
	// the timer fires — collapsing bursts from bulk uploads into a single
	// re-list per affected CState.
	wxTimer m_connectorRefreshTimer;
	std::set<std::wstring> m_connectorPendingRefreshPaths;
	static constexpr int kConnectorRefreshDebounceMs = 500;
	void OnConnectorRefreshTimer(wxTimerEvent& event);

	void ShowDirectoryTree(bool local, bool show);

	void ShowDropdownMenu(wxMenu* pMenu, wxToolBar* pToolBar, wxCommandEvent& event);

#ifdef __WXMSW__
	virtual WXLRESULT MSWWindowProc(WXUINT nMsg, WXWPARAM wParam, WXLPARAM lParam);
#endif

	void HandleResize();

	void SetupKeyboardAccelerators();

	void OnOptionsChanged(watched_options const& options);

	// Event handlers
	DECLARE_EVENT_TABLE()
	void OnSize(wxSizeEvent& event);
	void OnMenuHandler(wxCommandEvent& event);
	void OnCancel(wxCommandEvent&);
	void OnClose(wxCloseEvent& event);
	void OnRefresh(wxCommandEvent&);
	void OnTimer(wxTimerEvent& event);
	void OnProcessQueue(wxCommandEvent& event);
	void OnMenuEditSettings(wxCommandEvent&);
	void OnToggleToolBar(wxCommandEvent& event);
	void OnToggleLogView(wxCommandEvent&);
	void OnToggleDirectoryTreeView(wxCommandEvent& event);
	void OnToggleQueueView(wxCommandEvent& event);
	void OnFilter(wxCommandEvent& event);
	void OnFilterRightclicked(wxCommandEvent& event);
	void OnNavigationKeyEvent(wxNavigationKeyEvent& event);
	void OnChar(wxKeyEvent& event);
	void OnActivate(wxActivateEvent& event);
	void OnToolbarComparison(wxCommandEvent& event);
	void OnToolbarComparisonDropdown(wxCommandEvent& event);
	void OnDropdownComparisonMode(wxCommandEvent& event);
	void OnDropdownComparisonHide(wxCommandEvent& event);
	void OnIconize(wxIconizeEvent& event);
	void OnTaskBarClick(wxTaskBarIconEvent&);

	bool m_bInitDone{};
	bool m_bQuit{};
	wxEventType m_closeEvent{};
	wxTimer m_closeEventTimer;

	std::unique_ptr<TimeFormatter> time_formatter_;
	std::unique_ptr<login_manager> login_manager_;
	std::unique_ptr<KeyfilePasswordManager> keyfilePasswordManager_;
	std::unique_ptr<CAsyncRequestQueue> async_request_queue_;
	CMainFrameStateEventHandler* m_pStateEventHandler{};
	std::unique_ptr<CEditHandler> edit_handler_;

	CWindowStateManager* m_pWindowStateManager{};

	CQueue* m_pQueuePane{};

	wxTaskBarIcon* m_taskBarIcon{};

	int m_comparisonToggleAcceleratorId{};

	wxTimer startupTimer_;
};

#endif
