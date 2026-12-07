#include "fzconnector.h"
#include "Mainfrm.h"
#include "bookmarks_panel.h"

namespace {
// Build-type suffix appended to every title so debug and release builds
// are visually distinct at a glance. NDEBUG is set in the release CXXFLAGS.
#ifdef NDEBUG
constexpr wchar_t const* kBuildTypeSuffix = L"";
#else
constexpr wchar_t const* kBuildTypeSuffix = L" [DEBUG]";
#endif

inline wxString connector_fallback_title()
{
	return wxString(_T("The Connector  \u2014  FZConnector v")) +
	       wxString(_T(PACKAGE_VERSION_SHORT)) +
	       wxString(kBuildTypeSuffix);
}
}

#include "asyncrequestqueue.h"
#include "buildinfo.h"
#include "cmdline.h"
#include "commandqueue.h"
#include "../engine/connector/pipe_client.h"
#include "conditionaldialog.h"
#include "context_control.h"
#include "defaultfileexistsdlg.h"
#include "edithandler.h"
#include "encoding_converter.h"
#include "filelist_statusbar.h"
#include "fzconnectorapp.h"
#include "filter_manager.h"
#include "inputdialog.h"
#include "list_search_panel.h"
#include "local_recursive_operation.h"
#include "LocalListView.h"
#include "LocalTreeView.h"
#include "loginmanager.h"
#include "menu_bar.h"
#include "Options.h"
#include "power_management.h"
#include "queue.h"
#include "remote_recursive_operation.h"
#include "RemoteListView.h"
#include "RemoteTreeView.h"
#include "settings/settingsdialog.h"
#include "splitter.h"
#include "StatusView.h"
#include "state.h"
#include "timeformatting.h"
#include "themeprovider.h"
#include "toolbar.h"
#include "view.h"
#include "viewheader.h"
#include "window_state_manager.h"
#include "../include/version.h"

#ifdef __WXMSW__
#include <wx/module.h>
#endif
#include <wx/taskbar.h>

#include <functional>
#include <limits>
#include <map>

using namespace std::literals;

static int tab_hotkey_ids[10];

std::map<int, std::pair<std::function<void(wxTextEntry*)>, wxChar>> keyboardCommands;

extern wxTextEntry* GetSpecialTextEntry(wxWindow*, wxChar);

bool HandleKeyboardCommand(wxCommandEvent& event, wxWindow& parent)
{
	auto const& it = keyboardCommands.find(event.GetId());
	if (it == keyboardCommands.end()) {
		return false;
	}

	wxTextEntry* e = GetSpecialTextEntry(parent.FindFocus(), it->second.second);
	if (e) {
		it->second.first(e);
	}
	else {
		event.Skip();
	}
	return true;
}

BEGIN_EVENT_TABLE(CMainFrame, wxNavigationEnabled<wxFrame>)
	EVT_SIZE(CMainFrame::OnSize)
	EVT_MENU(wxID_ANY, CMainFrame::OnMenuHandler)
	EVT_TOOL(XRCID("ID_TOOLBAR_CANCEL"), CMainFrame::OnCancel)
	EVT_TOOL(XRCID("ID_TOOLBAR_REFRESH"), CMainFrame::OnRefresh)
	EVT_CLOSE(CMainFrame::OnClose)
	EVT_TIMER(wxID_ANY, CMainFrame::OnTimer)
	EVT_TOOL(XRCID("ID_TOOLBAR_PROCESSQUEUE"), CMainFrame::OnProcessQueue)
	EVT_TOOL(XRCID("ID_TOOLBAR_LOGVIEW"), CMainFrame::OnToggleLogView)
	EVT_TOOL(XRCID("ID_TOOLBAR_LOCALTREEVIEW"), CMainFrame::OnToggleDirectoryTreeView)
	EVT_TOOL(XRCID("ID_TOOLBAR_REMOTETREEVIEW"), CMainFrame::OnToggleDirectoryTreeView)
	EVT_TOOL(XRCID("ID_TOOLBAR_QUEUEVIEW"), CMainFrame::OnToggleQueueView)
	EVT_TOOL(XRCID("ID_TOOLBAR_FILTER"), CMainFrame::OnFilter)
	EVT_TOOL_RCLICKED(XRCID("ID_TOOLBAR_FILTER"), CMainFrame::OnFilterRightclicked)
	EVT_NAVIGATION_KEY(CMainFrame::OnNavigationKeyEvent)
	EVT_CHAR_HOOK(CMainFrame::OnChar)
	EVT_ACTIVATE(CMainFrame::OnActivate)
	EVT_TOOL(XRCID("ID_TOOLBAR_COMPARISON"), CMainFrame::OnToolbarComparison)
	EVT_TOOL_RCLICKED(XRCID("ID_TOOLBAR_COMPARISON"), CMainFrame::OnToolbarComparisonDropdown)
#ifdef EVT_TOOL_DROPDOWN
	EVT_TOOL_DROPDOWN(XRCID("ID_TOOLBAR_COMPARISON"), CMainFrame::OnToolbarComparisonDropdown)
#endif
	EVT_ICONIZE(CMainFrame::OnIconize)
END_EVENT_TABLE()

class CMainFrameStateEventHandler final : public CGlobalStateEventHandler
{
public:
	CMainFrameStateEventHandler(CMainFrame* pMainFrame)
	{
		m_pMainFrame = pMainFrame;

		CContextManager::Get()->RegisterHandler(this, STATECHANGE_REMOTE_IDLE, false);
		CContextManager::Get()->RegisterHandler(this, STATECHANGE_SERVER, false);

		CContextManager::Get()->RegisterHandler(this, STATECHANGE_CHANGEDCONTEXT, false);
	}

protected:
	virtual void OnStateChange(CState* pState, t_statechange_notifications notification, std::wstring const&, const void*) override
	{
		if (notification == STATECHANGE_CHANGEDCONTEXT) {
			// Connector-mode title: just the device name (or "The Connector"
			// as a placeholder before open_session arrives). Dropped the
			// " - FZConnector" suffix so the taskbar/alt-tab entry is exactly
			// the tail number.
			if (!pState || !pState->GetSite()) {
				m_pMainFrame->SetTitle(connector_fallback_title());
			}
			else {
				m_pMainFrame->SetTitle(pState->GetTitle());
			}

			return;
		}

		if (!pState) {
			return;
		}

		if (!m_pMainFrame->m_pContextControl) {
			return;
		}

		CContextControl::_context_controls* controls = m_pMainFrame->m_pContextControl->GetControlsFromState(pState);
		if (!controls) {
			return;
		}

		if (!controls->used()) {
			if (notification == STATECHANGE_REMOTE_IDLE || notification == STATECHANGE_SERVER) {
				pState->Disconnect();
			}

			return;
		}

		if (notification == STATECHANGE_SERVER) {
			if (pState == CContextManager::Get()->GetCurrentContext()) {
				Site const& site = pState->GetSite();
				if (!site) {
					m_pMainFrame->SetTitle(connector_fallback_title());
				}
				else {
					m_pMainFrame->SetTitle(pState->GetTitle());
				}
			}

			return;
		}
	}

	CMainFrame* m_pMainFrame;
};

CMainFrame::CMainFrame(COptions& options)
	: COptionChangeEventHandler(this)
	, options_(options)
	, m_engineContext(options, CustomEncodingConverter::Get())
	, m_local_bookmarks_(CBookmarksStore::Kind::Local, options)
	, m_remote_bookmarks_(CBookmarksStore::Kind::Remote, options)
	, m_comparisonToggleAcceleratorId(wxNewId())
{
	wxGetApp().AddStartupProfileRecord("CMainFrame::CMainFrame"sv);
	wxRect screen_size = CWindowStateManager::GetScreenDimensions();

	wxSize initial_size;
	initial_size.x = wxMin(1200, screen_size.GetWidth() - 10);
	initial_size.y = wxMin(950, screen_size.GetHeight() - 50);

	Create(NULL, -1, _T("FZConnector"), wxDefaultPosition, initial_size);
	SetSizeHints(700, 500);

#ifdef __WXMSW__
	// In order for the --close commandline argument to work,
	// there has to be a way to find other instances.
	// Create a hidden window with a title no other program uses
	wxWindow* pChild = new wxWindow();
	pChild->Hide();
	pChild->Create(this, wxID_ANY);
	::SetWindowText((HWND)pChild->GetHandle(), _T("FZConnector process identificator 3919DB0A-082D-4560-8E2F-381A35969FB4"));
#endif

#ifdef __WXMSW__
	SetIcon(wxICON(appicon));
#else
	SetIcons(CThemeProvider::GetIconBundle(_T("ART_FILEZILLA")));
#endif

	CPowerManagement::Create(this);

	time_formatter_ = std::make_unique<TimeFormatter>(options_);
	login_manager_ = std::make_unique<CLoginManager>();
	keyfilePasswordManager_ = std::make_unique<KeyfilePasswordManager>();

	// It's important that the context control gets created before our own state handler
	// so that contextchange events can be processed in the right order.
	m_pContextControl = new CContextControl(*this);

	m_pStatusBar = new CStatusBar(this, m_engineContext.GetActivityLogger(), options_, *time_formatter_);
	if (m_pStatusBar) {
		SetStatusBar(m_pStatusBar);
	}

	m_closeEventTimer.SetOwner(this);

	if (CFilterManager::HasActiveFilters(true)) {
		if (options_.get_int(OPTION_FILTERTOGGLESTATE)) {
			CFilterManager::ToggleFilters();
		}
	}

	CreateMenus();
	CreateMainToolBar();

	async_request_queue_ = std::make_unique<CAsyncRequestQueue>(this, options_, *time_formatter_);
	edit_handler_ = std::make_unique<CEditHandler>(options_);

	long style = wxSP_NOBORDER | wxSP_LIVE_UPDATE;

	wxSize clientSize = GetClientSize();

	m_pTopSplitter = new CSplitterWindowEx(this, -1, wxDefaultPosition, clientSize, style);
	m_pTopSplitter->SetMinimumPaneSize(50);

	m_pBottomSplitter = new CSplitterWindowEx(m_pTopSplitter, -1, wxDefaultPosition, wxDefaultSize, wxSP_NOBORDER | wxSP_LIVE_UPDATE);
	m_pBottomSplitter->SetMinimumPaneSize(20, 70);
	m_pBottomSplitter->SetSashGravity(1.0);

	const int message_log_position = options_.get_int(OPTION_MESSAGELOG_POSITION);
	m_pQueueLogSplitter = new CSplitterWindowEx(m_pBottomSplitter, -1, wxDefaultPosition, wxDefaultSize, wxSP_NOBORDER | wxSP_LIVE_UPDATE);
	m_pQueueLogSplitter->SetMinimumPaneSize(50, 250);
	m_pQueueLogSplitter->SetSashGravity(0.5);
	m_pQueuePane = new CQueue(m_pQueueLogSplitter, this, async_request_queue_.get(), *login_manager_);

	if (message_log_position == 1) {
		m_pStatusView = new CStatusView(m_pQueueLogSplitter, options_);
	}
	else {
		m_pStatusView = new CStatusView(m_pTopSplitter, options_);
	}

	m_pQueueView = m_pQueuePane->GetQueueView();

	if (edit_handler_) {
		edit_handler_->SetQueue(m_pQueueView);
	}

	m_pContextControl->Create(m_pBottomSplitter);

	m_pStateEventHandler = new CMainFrameStateEventHandler(this);

	m_pContextControl->RestoreTabs();

	switch (message_log_position) {
	case 1:
		m_pTopSplitter->Initialize(m_pBottomSplitter);
		if (options_.get_int(OPTION_SHOW_MESSAGELOG)) {
			if (options_.get_int(OPTION_SHOW_QUEUE)) {
				m_pQueueLogSplitter->SplitVertically(m_pQueuePane, m_pStatusView);
			}
			else {
				m_pQueueLogSplitter->Initialize(m_pStatusView);
				m_pQueuePane->Hide();
			}
		}
		else {
			if (options_.get_int(OPTION_SHOW_QUEUE)) {
				m_pStatusView->Hide();
				m_pQueueLogSplitter->Initialize(m_pQueuePane);
			}
			else {
				m_pQueuePane->Hide();
				m_pStatusView->Hide();
				m_pQueueLogSplitter->Hide();
			}
		}
		break;
	case 2:
		m_pTopSplitter->Initialize(m_pBottomSplitter);
		if (options_.get_int(OPTION_SHOW_QUEUE)) {
			m_pQueueLogSplitter->Initialize(m_pQueuePane);
		}
		else {
			m_pQueueLogSplitter->Hide();
			m_pQueuePane->Hide();
		}
		m_pQueuePane->AddPage(m_pStatusView, _("Message log"));
		break;
	default:
		if (options_.get_int(OPTION_SHOW_QUEUE)) {
			m_pQueueLogSplitter->Initialize(m_pQueuePane);
		}
		else {
			m_pQueuePane->Hide();
			m_pQueueLogSplitter->Hide();
		}
		if (options_.get_int(OPTION_SHOW_MESSAGELOG)) {
			m_pTopSplitter->SplitHorizontally(m_pStatusView, m_pBottomSplitter);
		}
		else {
			m_pStatusView->Hide();
			m_pTopSplitter->Initialize(m_pBottomSplitter);
		}
		break;
	}

	if (m_pQueueLogSplitter->IsShown()) {
		m_pBottomSplitter->SplitHorizontally(m_pContextControl, m_pQueueLogSplitter);
	}
	else {
		m_pQueueLogSplitter->Hide();
		m_pBottomSplitter->Initialize(m_pContextControl);
	}

	// Wrap the top splitter in an outer horizontal sizer so bookmark
	// side-panels can flank it without compressing the main content.
	// Panels start hidden; View menu entries toggle them and grow/shrink
	// the frame by kBookmarkPanelWidth.
	m_pLocalBookmarkPanel = new CBookmarkPanel(this, m_local_bookmarks_,
		[this](std::wstring const& p) { OnNavigateLocalBookmark(p); },
		CBookmarkPanel::SashSide::Right,
		[this](int width) { options_.set(OPTION_LOCAL_BOOKMARKS_WIDTH, width); });
	m_pRemoteBookmarkPanel = new CBookmarkPanel(this, m_remote_bookmarks_,
		[this](std::wstring const& p) { OnNavigateRemoteBookmark(p); },
		CBookmarkPanel::SashSide::Left,
		[this](int width) { options_.set(OPTION_REMOTE_BOOKMARKS_WIDTH, width); });
	// Initial width from saved options (defaults to kBookmarkPanelWidth
	// via the numeric_clamp default registered in Options.cpp).
	int const savedLocalWidth = options_.get_int(OPTION_LOCAL_BOOKMARKS_WIDTH);
	int const savedRemoteWidth = options_.get_int(OPTION_REMOTE_BOOKMARKS_WIDTH);
	m_pLocalBookmarkPanel->SetMinSize(wxSize(
		savedLocalWidth > 0 ? savedLocalWidth : kBookmarkPanelWidth, -1));
	m_pRemoteBookmarkPanel->SetMinSize(wxSize(
		savedRemoteWidth > 0 ? savedRemoteWidth : kBookmarkPanelWidth, -1));
	m_pLocalBookmarkPanel->Hide();
	m_pRemoteBookmarkPanel->Hide();

	auto* outerSizer = new wxBoxSizer(wxHORIZONTAL);
	outerSizer->Add(m_pLocalBookmarkPanel, 0, wxEXPAND);
	outerSizer->Add(m_pTopSplitter, 1, wxEXPAND);
	outerSizer->Add(m_pRemoteBookmarkPanel, 0, wxEXPAND);
	SetSizer(outerSizer);

	wxGetApp().AddStartupProfileRecord("CMainFrame::CMainFrame pre layout"sv);
	m_pWindowStateManager = new CWindowStateManager(this, options_);
	if (!wxGetApp().IsConnectorMode()) {
		m_pWindowStateManager->Restore(OPTION_MAINWINDOW_POSITION);
	}
	else {
		// In connector mode, use default centered position
		SetSize(1024, 768);
		CentreOnScreen();
	}

	// Restore bookmark panel visibility before the first Layout so the
	// outer sizer sees the correct shown/hidden state. Pass
	// resize_frame=false: the saved window size already includes any
	// panel widths, so growing the frame again would overshoot.
	bool const showLocalBookmarks = options_.get_int(OPTION_LOCAL_BOOKMARKS_VISIBLE) != 0;
	bool const showRemoteBookmarks = options_.get_int(OPTION_REMOTE_BOOKMARKS_VISIBLE) != 0;
	if (showLocalBookmarks) {
		ToggleBookmarkPanel(true, true, false);
	}
	if (showRemoteBookmarks) {
		ToggleBookmarkPanel(false, true, false);
	}
	if (wxMenuBar* mb = GetMenuBar()) {
		mb->Check(XRCID("ID_VIEW_LOCAL_BOOKMARKS"), showLocalBookmarks);
		mb->Check(XRCID("ID_VIEW_REMOTE_BOOKMARKS"), showRemoteBookmarks);
	}

	Layout();
	HandleResize();

	if (!RestoreSplitterPositions()) {
		SetDefaultSplitterPositions();
	}

	SetupKeyboardAccelerators();

	ConnectNavigationHandler(m_pStatusView);
	ConnectNavigationHandler(m_pQueuePane);


	FixTabOrder();

	options_.watch(OPTION_ICONS_THEME, this);
	options_.watch(OPTION_ICONS_SCALE, this);
	options_.watch(OPTION_MESSAGELOG_POSITION, this);
	options_.watch(OPTION_FILEPANE_LAYOUT, this);
	options_.watch(OPTION_FILEPANE_SWAP, this);

	// Delay call to PostInitialize, otherwise macOS gets really confused about the right mouse button...
	startupTimer_.SetOwner(this);
	startupTimer_.Start(1, true);
}

CMainFrame::~CMainFrame()
{
	wxGetApp().ShutdownConnectorPipe();
	options_.unwatch_all(this);

	CPowerManagement::Destroy();

	delete m_pStateEventHandler;

	if (m_pQueueView) {
		m_pQueueView->Quit(true);
	}

	delete m_pContextControl;
	m_pContextControl = 0;

	CContextManager::Get()->DestroyAllStates();
	async_request_queue_.reset();

	// This might leave temporary files behind
	// edit handler should clean them on next startup
	edit_handler_.reset();

	delete m_taskBarIcon;
}

void CMainFrame::HandleResize()
{
	wxSize clientSize = GetClientSize();
	if (clientSize.y <= 0) { // Can happen if restoring from tray on XP if using ugly XP themes
		return;
	}

	// The frame now owns an outer horizontal sizer that flanks the top
	// splitter with optional bookmark side-panels. Calling Layout() lets
	// the sizer place the splitter in the remaining middle column;
	// setting m_pTopSplitter->SetSize(0,0,w,h) directly (as this did
	// before the bookmark feature) would paint it over the panels.
	if (GetSizer()) {
		Layout();
	}
	else if (m_pTopSplitter) {
		m_pTopSplitter->SetSize(0, 0, clientSize.GetWidth(), clientSize.GetHeight());
	}
}

void CMainFrame::OnSize(wxSizeEvent &event)
{
	wxFrame::OnSize(event);

	if (!m_pBottomSplitter) {
		return;
	}

	HandleResize();
}

void CMainFrame::CreateMenus()
{
	wxGetApp().AddStartupProfileRecord("CMainFrame::CreateMenus"sv);
	CMenuBar* old = m_pMenuBar;

	m_pMenuBar = new CMenuBar(*this, options_);

	SetMenuBar(m_pMenuBar);
	delete old;
}

void CMainFrame::OnMenuHandler(wxCommandEvent &event)
{
	if (!wxDialogEx::IsActiveTLW(this)) {
		return;
	}

	auto const id = event.GetId();
	if (id == XRCID("ID_CANCEL")) {
		OnCancel(event);
	}
	else if (id == XRCID("ID_REFRESH")) {
		OnRefresh(event);
	}
	else if (id == XRCID("ID_VIEW_TOOLBAR")) {
		OnToggleToolBar(event);
	}
	else if (id == XRCID("ID_VIEW_MESSAGELOG")) {
		OnToggleLogView(event);
	}
	else if (id == XRCID("ID_VIEW_LOCALTREE")) {
		OnToggleDirectoryTreeView(event);
	}
	else if (id == XRCID("ID_VIEW_REMOTETREE")) {
		OnToggleDirectoryTreeView(event);
	}
	else if (id == XRCID("ID_VIEW_QUEUE")) {
		OnToggleQueueView(event);
	}
	else if (id == XRCID("ID_VIEW_LOCAL_BOOKMARKS")) {
		ToggleBookmarkPanel(true, event.IsChecked());
	}
	else if (id == XRCID("ID_VIEW_REMOTE_BOOKMARKS")) {
		ToggleBookmarkPanel(false, event.IsChecked());
	}
	else if (id == XRCID("ID_MENU_VIEW_FILTERS")) {
		OnFilter(event);
	}
	else if (id == XRCID("ID_COMPARE_SIZE")) {
		OnDropdownComparisonMode(event);
	}
	else if (id == XRCID("ID_COMPARE_DATE")) {
		OnDropdownComparisonMode(event);
	}
	else if (id == XRCID("ID_COMPARE_HIDEIDENTICAL")) {
		OnDropdownComparisonHide(event);
	}
	else if (id == XRCID("wxID_EXIT")) {
		Close();
	}
	else if (id == XRCID("wxID_PREFERENCES")) {
		OnMenuEditSettings(event);
	}
	// Debug menu
	else if (id == XRCID("ID_CLEARCACHE_LAYOUT")) {
		CWrapEngine::ClearCache();
	}
	else if (id == XRCID("ID_MENU_TRANSFER_FILEEXISTS")) {
		CDefaultFileExistsDlg dlg;
		dlg.Run(this, false);
	}
	else if (id == XRCID("ID_MENU_FILE_EDITED")) {
		CEditHandlerStatusDialog dlg(this, options_, edit_handler_.get());
		dlg.ShowModal();
	}
	else if (id == XRCID("ID_MENU_TRANSFER_PROCESSQUEUE")) {
		if (m_pQueueView) {
			m_pQueueView->SetActive(event.IsChecked());
		}
	}
	else if (id == XRCID("ID_MENU_VIEW_FILELISTSTATUSBAR")) {
		bool show = options_.get_int(OPTION_FILELIST_STATUSBAR) == 0;
		options_.set(OPTION_FILELIST_STATUSBAR, show ? 1 : 0);
		CContextControl::_context_controls* controls = m_pContextControl ? m_pContextControl->GetCurrentControls() : 0;
		if (controls && controls->pLocalListViewPanel) {
			auto* pStatusBar = controls->pLocalListViewPanel->GetStatusBar();
			if (pStatusBar) {
				pStatusBar->Show(show);
				wxSizeEvent evt;
				controls->pLocalListViewPanel->ProcessWindowEvent(evt);
			}
		}
		if (controls && controls->pRemoteListViewPanel) {
			auto* pStatusBar = controls->pRemoteListViewPanel->GetStatusBar();
			if (pStatusBar) {
				pStatusBar->Show(show);
				wxSizeEvent evt;
				controls->pRemoteListViewPanel->ProcessWindowEvent(evt);
			}
		}
	}
	else if (id == m_comparisonToggleAcceleratorId) {
		CState* pState = CContextManager::Get()->GetCurrentContext();
		if (!pState) {
			return;
		}

		int old_mode = options_.get_int(OPTION_COMPARISONMODE);
		options_.set(OPTION_COMPARISONMODE, old_mode ? 0 : 1);

		CComparisonManager* pComparisonManager = pState->GetComparisonManager();
		if (pComparisonManager && pComparisonManager->IsComparing()) {
			pComparisonManager->CompareListings();
		}
	}
	else if (HandleKeyboardCommand(event, *this)) {
		return;
	}
	else {
		for (int i = 0; i < 10; ++i) {
			if (id != tab_hotkey_ids[i]) {
				continue;
			}

			if (!m_pContextControl) {
				return;
			}

			int sel = i - 1;
			if (sel < 0) {
				sel = 9;
			}
			m_pContextControl->SelectTab(sel);

			return;
		}

		event.Skip();
	}
}

void CMainFrame::OnEngineEvent(CFZConnectorEngine* engine)
{
	const std::vector<CState*> *pStates = CContextManager::Get()->GetAllStates();
	CState* pState = 0;
	for (std::vector<CState*>::const_iterator iter = pStates->begin(); iter != pStates->end(); ++iter) {
		if ((*iter)->engine_.get() != engine) {
			continue;
		}

		pState = *iter;
		break;
	}
	if (!pState) {
		return;
	}

	std::unique_ptr<CNotification> pNotification = pState->engine_->GetNextNotification();
	while (pNotification) {
		switch (pNotification->GetID())
		{
		case nId_logmsg:
			if (m_pStatusView) {
				m_pStatusView->AddToLog(std::move(static_cast<CLogmsgNotification&>(*pNotification.get())));
			}
			if (options_.get_int(OPTION_MESSAGELOG_POSITION) == 2 && m_pQueuePane) {
				m_pQueuePane->Highlight(3);
			}
			break;
		case nId_operation:
			if (pState->m_pCommandQueue) {
				pState->m_pCommandQueue->Finish(unique_static_cast<COperationNotification>(std::move(pNotification)));
			}
			if (m_bQuit) {
				Close();
				return;
			}
			break;
		case nId_listing:
			{
				auto const& listingNotification = static_cast<CDirectoryListingNotification const&>(*pNotification.get());
				if (pState->m_pCommandQueue) {
					pState->m_pCommandQueue->ProcessDirectoryListing(listingNotification);
				}
			}
			break;
		case nId_asyncrequest:
			{
				auto pAsyncRequest = unique_static_cast<CAsyncRequestNotification>(std::move(pNotification));
				if (pAsyncRequest->GetRequestID() == reqId_fileexists) {
					if (m_pQueueView) {
						m_pQueueView->ProcessNotification(pState->engine_.get(), std::move(pAsyncRequest));
					}
				}
				else {
					if (async_request_queue_) {
						async_request_queue_->AddRequest(pState->engine_.get(), std::move(pAsyncRequest));
					}
				}
			}
			break;
		case nId_transferstatus:
			if (m_pQueueView) {
				m_pQueueView->ProcessNotification(pState->engine_.get(), std::move(pNotification));
			}
			break;
		case nId_local_dir_created:
			if (pState) {
				auto const& localDirCreatedNotification = static_cast<CLocalDirCreatedNotification const&>(*pNotification.get());
				pState->LocalDirCreated(localDirCreatedNotification.dir);
			}
			break;
		default:
			break;
		}

		pNotification = pState->engine_.get()->GetNextNotification();
	}
}

bool CMainFrame::CreateMainToolBar()
{
	wxGetApp().AddStartupProfileRecord("CMainFrame::CreateMainToolBar"sv);
	if (m_pToolBar) {
		SetToolBar(0);
		delete m_pToolBar;
		m_pToolBar = 0;
	}

	if (options_.get_int(OPTION_TOOLBAR_HIDDEN) != 0) {
		return true;
	}

	m_pToolBar = new CToolBar(*this, options_);

	return true;
}

void CMainFrame::OnCancel(wxCommandEvent&)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState || pState->m_pCommandQueue->Idle()) {
		return;
	}

	if (wxMessageBoxEx(_("Really cancel current operation?"), _T("FZConnector"), wxYES_NO | wxICON_QUESTION) == wxYES) {
		pState->m_pCommandQueue->Cancel();
		pState->GetRemoteRecursiveOperation()->StopRecursiveOperation();
	}
}

#ifdef __WXMSW__

BOOL CALLBACK FzEnumThreadWndProc(HWND hwnd, LPARAM lParam)
{
	// This function enumerates all dialogs and calls EndDialog for them
	TCHAR buffer[10];
	int c = GetClassName(hwnd, buffer, 9);
	// #32770 is the dialog window class.
	if (c && !_tcscmp(buffer, _T("#32770")))
	{
		*((bool*)lParam) = true;
		EndDialog(hwnd, IDCANCEL);
		return FALSE;
	}

	return TRUE;
}
#endif //__WXMSW__


bool CMainFrame::CloseDialogsAndQuit(wxCloseEvent &event)
{
	if (m_taskBarIcon) {
		delete m_taskBarIcon;
		m_taskBarIcon = 0;
		m_closeEvent = event.GetEventType();
		m_closeEventTimer.Start(1, true);
		return false;
	}

	// We need to close all other top level windows on the stack before closing the main frame.
	// In other words, all open dialogs need to be closed.
	static int prev_size = 0;

	int size = wxTopLevelWindows.size();
	static wxTopLevelWindow* pLast = 0;
	if (wxTopLevelWindows.size()) {
		wxWindowList::reverse_iterator iter = wxTopLevelWindows.rbegin();
		wxTopLevelWindow* pTop = (wxTopLevelWindow*)(*iter);
		while (pTop != this && (size != prev_size || pLast != pTop)) {
			if (!pTop) {
				++iter;
				if (iter == wxTopLevelWindows.rend()) {
					break;
				}
				pTop = (wxTopLevelWindow*)(*iter);
				continue;
			}

			wxDialog* pDialog = dynamic_cast<wxDialog*>(pTop);
			if (pDialog && pDialog->IsModal()) {
				pDialog->EndModal(wxID_CANCEL);
			}
			else {
				wxWindow* pParent = pTop->GetParent();
				if (m_pQueuePane && pParent == m_pQueuePane) {
					// It's the AUI frame manager hint window. Ignore it
					++iter;
					if (iter == wxTopLevelWindows.rend()) {
						break;
					}
					pTop = (wxTopLevelWindow*)(*iter);
					continue;
				}
				wxString title = pTop->GetTitle();
				pTop->Destroy();
			}

			prev_size = size;
			pLast = pTop;

			m_closeEvent = event.GetEventType();
			m_closeEventTimer.Start(1, true);

			return false;
		}
	}

#ifdef __WXMSW__
	// wxMessageBoxEx does not use wxTopLevelWindow, close it too
	bool dialog = false;
	EnumThreadWindows(GetCurrentThreadId(), FzEnumThreadWndProc, (LPARAM)&dialog);
	if (dialog) {
		m_closeEvent = event.GetEventType();
		m_closeEventTimer.Start(1, true);

		return false;
	}
#endif //__WXMSW__

	// At this point all other top level windows should be closed.
	return true;
}


void CMainFrame::OnClose(wxCloseEvent &event)
{
	if (!m_bQuit) {
		static bool quit_confirmation_displayed = false;
		if (quit_confirmation_displayed && event.CanVeto()) {
			event.Veto();
			return;
		}
		if (event.CanVeto()) {
			quit_confirmation_displayed = true;

			if (m_pQueueView && m_pQueueView->IsActive()) {
				CConditionalDialog dlg(this, CConditionalDialog::confirmexit, CConditionalDialog::yesno, options_);
				dlg.SetTitle(_("Close FZConnector"));

				dlg.AddText(_("File transfers still in progress."));
				dlg.AddText(_("Do you really want to close FZConnector?"));

				if (!dlg.Run()) {
					event.Veto();
					quit_confirmation_displayed = false;
					return;
				}
				if (m_bQuit) {
					return;
				}
			}

			if (edit_handler_) {
				if (edit_handler_->GetFileCount(CEditHandler::remote, CEditHandler::edit) || edit_handler_->GetFileCount(CEditHandler::none, CEditHandler::upload) ||
					edit_handler_->GetFileCount(CEditHandler::none, CEditHandler::upload_and_remove) ||
					edit_handler_->GetFileCount(CEditHandler::none, CEditHandler::upload_and_remove_failed))
				{
					CConditionalDialog dlg(this, CConditionalDialog::confirmexit_edit, CConditionalDialog::yesno, options_);
					dlg.SetTitle(_("Close FZConnector"));

					dlg.AddText(_("Some files are still being edited or need to be uploaded."));
					dlg.AddText(_("If you close FZConnector, your changes will be lost."));
					dlg.AddText(_("Do you really want to close FZConnector?"));

					if (!dlg.Run()) {
						event.Veto();
						quit_confirmation_displayed = false;
						return;
					}
					if (m_bQuit) {
						return;
					}
				}
			}
			quit_confirmation_displayed = false;
		}

		if (m_pWindowStateManager) {
			m_pWindowStateManager->Remember(OPTION_MAINWINDOW_POSITION);
			delete m_pWindowStateManager;
			m_pWindowStateManager = 0;
		}

		RememberSplitterPositions();

		m_bQuit = true;
	}

	Show(false);
	if (!CloseDialogsAndQuit(event)) {
		return;
	}

	m_pStatusBar = 0;
	m_pMenuBar = 0;
	m_pToolBar = 0;

	// We're no longer interested in these events
	delete m_pStateEventHandler;
	m_pStateEventHandler = 0;

	if (m_pQueueView && !m_pQueueView->Quit()) {
		if (event.CanVeto()) {
			event.Veto();
		}
		return;
	}

	if (edit_handler_) {
		edit_handler_->RemoveAll(true);
		edit_handler_.reset();
	}

	bool res = true;
	const std::vector<CState*> *pStates = CContextManager::Get()->GetAllStates();
	for (CState* pState : *pStates) {
		if (pState->GetLocalRecursiveOperation()) {
			pState->GetLocalRecursiveOperation()->StopRecursiveOperation();
		}
		if (pState->GetRemoteRecursiveOperation()) {
			pState->GetRemoteRecursiveOperation()->StopRecursiveOperation();
		}

		if (pState->m_pCommandQueue) {
			if (!pState->m_pCommandQueue->Quit()) {
				res = false;
			}
		}
	}

	if (!res) {
		if (event.CanVeto()) {
			event.Veto();
		}
		return;
	}

	// All veto points have passed. Stop the app-owned reader before engines
	// and the frame are destroyed; queued UI callbacks are suppressed by the
	// callback gate. The destructor keeps an idempotent fallback.
	wxGetApp().ShutdownConnectorPipe();

	if (m_pContextControl) {
		CContextControl::_context_controls* controls = m_pContextControl->GetCurrentControls();
		if (controls) {
			if (controls->pLocalListView) {
				controls->pLocalListView->SaveColumnSettings(options_, OPTION_LOCALFILELIST_COLUMN_WIDTHS, OPTION_LOCALFILELIST_COLUMN_SHOWN, OPTION_LOCALFILELIST_COLUMN_ORDER);
			}
			if (controls->pRemoteListView) {
				controls->pRemoteListView->SaveColumnSettings(options_, OPTION_REMOTEFILELIST_COLUMN_WIDTHS, OPTION_REMOTEFILELIST_COLUMN_SHOWN, OPTION_REMOTEFILELIST_COLUMN_ORDER);
			}
		}

		m_pContextControl->SaveTabs();
	}

	for (std::vector<CState*>::const_iterator iter = pStates->begin(); iter != pStates->end(); ++iter) {
		CState *pState = *iter;
		if (!pState) {
			continue;
		}
		if (async_request_queue_) {
			async_request_queue_->ClearPending(pState->engine_.get());
		}
		pState->DestroyEngine();
	}

	bool filters_toggled = CFilterManager::HasActiveFilters(true) && !CFilterManager::HasActiveFilters(false);
	options_.set(OPTION_FILTERTOGGLESTATE, filters_toggled ? 1 : 0);

	Destroy();
}

void CMainFrame::OnRefresh(wxCommandEvent &)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	bool clear_cache = false;
	if (wxGetKeyState(WXK_CONTROL)) {
		clear_cache = true;
	}
	pState->RefreshRemote(clear_cache);
	pState->RefreshLocal();
}

void CMainFrame::OnTimer(wxTimerEvent& event)
{
	if (event.GetId() == m_closeEventTimer.GetId()) {
		if (m_closeEvent == 0) {
			return;
		}

		// When we get idle event, a dialog's event loop has been left.
		// Now we can close the top level window on the stack.
		wxCloseEvent *evt = new wxCloseEvent(m_closeEvent);
		evt->SetCanVeto(false);
		QueueEvent(evt);
	}
	else if (event.GetId() == startupTimer_.GetId()) {
		PostInitialize();
	}
	else if (event.GetId() == m_connectorRefreshTimer.GetId()) {
		OnConnectorRefreshTimer(event);
	}
}

void CMainFrame::OnProcessQueue(wxCommandEvent& event)
{
	if (m_pQueueView) {
		m_pQueueView->SetActive(event.IsChecked());
	}
}

void CMainFrame::OnMenuEditSettings(wxCommandEvent&)
{
	CSettingsDialog dlg(options_, *login_manager_, m_engineContext);
	if (!dlg.Create(this)) {
		return;
	}

	int oldShowDebugMenu = options_.get_int(OPTION_DEBUG_MENU) != 0;

	int res = dlg.ShowModal();
	if (res != wxID_OK) {
		return;
	}

	if (oldShowDebugMenu != options_.get_int(OPTION_DEBUG_MENU)) {
		CreateMenus();
	}

	CheckChangedSettings();
}

void CMainFrame::OnToggleLogView(wxCommandEvent&)
{
	if (!m_pTopSplitter) {
		return;
	}

	bool shown;

	if (options_.get_int(OPTION_MESSAGELOG_POSITION) == 1) {
		if (!m_pQueueLogSplitter) {
			return;
		}
		if (m_pQueueLogSplitter->IsSplit()) {
			m_pQueueLogSplitter->Unsplit(m_pStatusView);
			shown = false;
		}
		else if (m_pStatusView->IsShown()) {
			m_pStatusView->Hide();
			m_pBottomSplitter->Unsplit(m_pQueueLogSplitter);
			shown = false;
		}
		else if (!m_pQueueLogSplitter->IsShown()) {
			m_pQueueLogSplitter->Initialize(m_pStatusView);
			m_pBottomSplitter->SplitHorizontally(m_pContextControl, m_pQueueLogSplitter);
			shown = true;
		}
		else {
			m_pQueueLogSplitter->SplitVertically(m_pQueuePane, m_pStatusView);
			shown = true;
		}
	}
	else {
		if (m_pTopSplitter->IsSplit()) {
			m_pTopSplitter->Unsplit(m_pStatusView);
			shown = false;
		}
		else {
			m_pTopSplitter->SplitHorizontally(m_pStatusView, m_pBottomSplitter);
			shown = true;
		}
	}

	if (options_.get_int(OPTION_MESSAGELOG_POSITION) != 2) {
		options_.set(OPTION_SHOW_MESSAGELOG, shown);
	}
}

void CMainFrame::OnToggleDirectoryTreeView(wxCommandEvent& event)
{
	if (!m_pContextControl) {
		return;
	}

	CContextControl::_context_controls* controls = m_pContextControl->GetCurrentControls();
	if (!controls) {
		return;
	}

	bool const local = event.GetId() == XRCID("ID_TOOLBAR_LOCALTREEVIEW") || event.GetId() == XRCID("ID_VIEW_LOCALTREE");
	CSplitterWindowEx* splitter = local ? controls->pLocalSplitter : controls->pRemoteSplitter;
	bool show = !splitter->IsSplit();
	ShowDirectoryTree(local, show);
}

void CMainFrame::ShowDirectoryTree(bool local, bool show)
{
	if (!m_pContextControl) {
		return;
	}

	const int layout = options_.get_int(OPTION_FILEPANE_LAYOUT);
	const int swap = options_.get_int(OPTION_FILEPANE_SWAP);
	for (int i = 0; i < m_pContextControl->GetTabCount(); ++i) {
		CContextControl::_context_controls* controls = m_pContextControl->GetControlsFromTabIndex(i);
		if (!controls) {
			continue;
		}

		CSplitterWindowEx* splitter = local ? controls->pLocalSplitter : controls->pRemoteSplitter;
		CView* tree = local ? controls->pLocalTreeViewPanel : controls->pRemoteTreeViewPanel;
		CView* list = local ? controls->pLocalListViewPanel : controls->pRemoteListViewPanel;

		if (show && !splitter->IsSplit()) {
			tree->SetHeader(list->DetachHeader());

			if (layout == 3 && swap) {
				splitter->SplitVertically(list, tree);
			}
			else if (layout) {
				splitter->SplitVertically(tree, list);
			}
			else {
				splitter->SplitHorizontally(tree, list);
			}
		}
		else if (!show && splitter->IsSplit()) {
			list->SetHeader(tree->DetachHeader());
			splitter->Unsplit(tree);
		}
	}

	options_.set(local ? OPTION_SHOW_TREE_LOCAL : OPTION_SHOW_TREE_REMOTE, show);
}

void CMainFrame::OnToggleQueueView(wxCommandEvent&)
{
	if (!m_pBottomSplitter) {
		return;
	}

	bool shown;
	if (options_.get_int(OPTION_MESSAGELOG_POSITION) == 1) {
		if (!m_pQueueLogSplitter) {
			return;
		}
		if (m_pQueueLogSplitter->IsSplit()) {
			m_pQueueLogSplitter->Unsplit(m_pQueuePane);
			shown = false;
		}
		else if (m_pQueuePane->IsShown()) {
			m_pQueuePane->Hide();
			m_pBottomSplitter->Unsplit(m_pQueueLogSplitter);
			shown = false;
		}
		else if (!m_pQueueLogSplitter->IsShown()) {
			m_pQueueLogSplitter->Initialize(m_pQueuePane);
			m_pBottomSplitter->SplitHorizontally(m_pContextControl, m_pQueueLogSplitter);
			shown = true;
		}
		else {
			m_pQueueLogSplitter->SplitVertically(m_pQueuePane, m_pStatusView);
			shown = true;
		}
	}
	else {
		if (m_pBottomSplitter->IsSplit()) {
			m_pBottomSplitter->Unsplit(m_pQueueLogSplitter);
		}
		else {
			m_pQueueLogSplitter->Initialize(m_pQueuePane);
			m_pBottomSplitter->SplitHorizontally(m_pContextControl, m_pQueueLogSplitter);
		}
		shown = m_pBottomSplitter->IsSplit();
	}

	options_.set(OPTION_SHOW_QUEUE, shown);
}

void CMainFrame::OnFilter(wxCommandEvent& event)
{
	if (wxGetKeyState(WXK_SHIFT)) {
		OnFilterRightclicked(event);
		return;
	}

	bool const oldActive = CFilterManager::HasActiveFilters();

	CFilterDialog dlg;
	dlg.Create(this);
	dlg.ShowModal();

	if (oldActive == CFilterManager::HasActiveFilters() && m_pToolBar) {
		// Restore state
		m_pToolBar->ToggleTool(XRCID("ID_TOOLBAR_FILTER"), oldActive);
	}
}

void CMainFrame::UpdateLayout()
{
	int const layout = options_.get_int(OPTION_FILEPANE_LAYOUT);
	int const swap = options_.get_int(OPTION_FILEPANE_SWAP);

	int const messagelog_position = options_.get_int(OPTION_MESSAGELOG_POSITION);

	// First handle changes in message log position as it can make size of the other panes change
	{
		bool shown = m_pStatusView->IsShown();
		wxWindow* parent = m_pStatusView->GetParent();

		bool changed;
		if (parent == m_pTopSplitter && messagelog_position != 0) {
			if (shown) {
				m_pTopSplitter->Unsplit(m_pStatusView);
			}
			changed = true;
		}
		else if (parent == m_pQueueLogSplitter && messagelog_position != 1) {
			if (shown) {
				if (m_pQueueLogSplitter->IsSplit()) {
					m_pQueueLogSplitter->Unsplit(m_pStatusView);
				}
				else {
					m_pBottomSplitter->Unsplit(m_pQueueLogSplitter);
				}
			}
			changed = true;
		}
		else if (parent != m_pTopSplitter && parent != m_pQueueLogSplitter && messagelog_position != 2) {
			m_pQueuePane->RemovePage(3);
			changed = true;
			shown = true;
		}
		else {
			changed = false;
		}

		if (changed) {
			switch (messagelog_position) {
			default:
				m_pStatusView->Reparent(m_pTopSplitter);
				if (shown) {
					m_pTopSplitter->SplitHorizontally(m_pStatusView, m_pBottomSplitter);
				}
				break;
			case 1:
				m_pStatusView->Reparent(m_pQueueLogSplitter);
				if (shown) {
					if (m_pQueueLogSplitter->IsShown()) {
						m_pQueueLogSplitter->SplitVertically(m_pQueuePane, m_pStatusView);
					}
					else {
						m_pQueueLogSplitter->Initialize(m_pStatusView);
						m_pBottomSplitter->SplitHorizontally(m_pContextControl, m_pQueueLogSplitter);
					}
				}
				break;
			case 2:
				m_pQueuePane->AddPage(m_pStatusView, _("Message log"));
				break;
			}
		}
	}

	// Now the other panes
	for (int i = 0; i < m_pContextControl->GetTabCount(); ++i) {
		CContextControl::_context_controls *controls = m_pContextControl->GetControlsFromTabIndex(i);
		if (!controls) {
			continue;
		}

		int mode;
		if (!layout || layout == 2 || layout == 3) {
			mode = wxSPLIT_VERTICAL;
		}
		else {
			mode = wxSPLIT_HORIZONTAL;
		}

		int isMode = controls->pViewSplitter->GetSplitMode();

		int isSwap = controls->pViewSplitter->GetWindow1() == controls->pRemoteSplitter ? 1 : 0;

		if (mode != isMode || swap != isSwap) {
			controls->pViewSplitter->Unsplit();
			if (mode == wxSPLIT_VERTICAL) {
				if (swap) {
					controls->pViewSplitter->SplitVertically(controls->pRemoteSplitter, controls->pLocalSplitter);
				}
				else {
					controls->pViewSplitter->SplitVertically(controls->pLocalSplitter, controls->pRemoteSplitter);
				}
			}
			else {
				if (swap) {
					controls->pViewSplitter->SplitHorizontally(controls->pRemoteSplitter, controls->pLocalSplitter);
				}
				else {
					controls->pViewSplitter->SplitHorizontally(controls->pLocalSplitter, controls->pRemoteSplitter);
				}
			}
		}

		if (controls->pLocalSplitter->IsSplit()) {
			if (!layout) {
				mode = wxSPLIT_HORIZONTAL;
			}
			else {
				mode = wxSPLIT_VERTICAL;
			}

			wxWindow* pFirst;
			wxWindow* pSecond;
			if (layout == 3 && swap) {
				pFirst = controls->pLocalListViewPanel;
				pSecond = controls->pLocalTreeViewPanel;
			}
			else {
				pFirst = controls->pLocalTreeViewPanel;
				pSecond = controls->pLocalListViewPanel;
			}

			if (mode != controls->pLocalSplitter->GetSplitMode() || pFirst != controls->pLocalSplitter->GetWindow1()) {
				controls->pLocalSplitter->Unsplit();
				if (mode == wxSPLIT_VERTICAL) {
					controls->pLocalSplitter->SplitVertically(pFirst, pSecond);
				}
				else {
					controls->pLocalSplitter->SplitHorizontally(pFirst, pSecond);
				}
			}
		}

		if (controls->pRemoteSplitter->IsSplit()) {
			if (!layout) {
				mode = wxSPLIT_HORIZONTAL;
			}
			else {
				mode = wxSPLIT_VERTICAL;
			}

			wxWindow* pFirst;
			wxWindow* pSecond;
			if (layout == 3 && !swap) {
				pFirst = controls->pRemoteListViewPanel;
				pSecond = controls->pRemoteTreeViewPanel;
			}
			else {
				pFirst = controls->pRemoteTreeViewPanel;
				pSecond = controls->pRemoteListViewPanel;
			}

			if (mode != controls->pRemoteSplitter->GetSplitMode() || pFirst != controls->pRemoteSplitter->GetWindow1()) {
				controls->pRemoteSplitter->Unsplit();
				if (mode == wxSPLIT_VERTICAL) {
					controls->pRemoteSplitter->SplitVertically(pFirst, pSecond);
				}
				else {
					controls->pRemoteSplitter->SplitHorizontally(pFirst, pSecond);
				}
			}
		}

		if (layout == 3) {
			if (!swap) {
				controls->pRemoteSplitter->SetSashGravity(1.0);
				controls->pLocalSplitter->SetSashGravity(0.0);
			}
			else {
				controls->pLocalSplitter->SetSashGravity(1.0);
				controls->pRemoteSplitter->SetSashGravity(0.0);
			}
		}
		else {
			controls->pLocalSplitter->SetSashGravity(0.0);
			controls->pRemoteSplitter->SetSashGravity(0.0);
		}
	}
}

bool CMainFrame::ConnectToSite(Site & data, CServerPath const& remoteDir, CState* pState)
{
	if (!login_manager_ || !login_manager_->GetPassword(data, false)) {
		return false;
	}

	if (!pState) {
		pState = CContextManager::Get()->GetCurrentContext();
		if (!pState) {
			return false;
		}
	}

	return pState->Connect(data, remoteDir, false);
}

void CMainFrame::CheckChangedSettings()
{
	if (async_request_queue_) {
		async_request_queue_->RecheckDefaults();
	}

}

void CMainFrame::ConnectNavigationHandler(wxEvtHandler* handler)
{
	if (!handler) {
		return;
	}

	handler->Connect(wxEVT_NAVIGATION_KEY, wxNavigationKeyEventHandler(CMainFrame::OnNavigationKeyEvent), 0, this);
}

void CMainFrame::OnNavigationKeyEvent(wxNavigationKeyEvent& event)
{
	event.Skip();
}

void CMainFrame::OnChar(wxKeyEvent& event)
{
	if (event.GetKeyCode() == WXK_F7) {
		auto * controls = m_pContextControl->GetCurrentControls();
		if (controls) {
			controls->SwitchFocusedSide();
		}
		return;
	}
	else if (event.GetKeyCode() != WXK_F6) {
		event.Skip();
		return;
	}

	// F6 cycles focus between the local / remote view headers.
	std::list<wxWindow*> windowOrder;
	CContextControl::_context_controls* controls = m_pContextControl->GetCurrentControls();
	if (controls) {
		windowOrder.push_back(controls->pLocalViewHeader);
		windowOrder.push_back(controls->pRemoteViewHeader);
	}

	wxWindow* focused = FindFocus();

	bool skipFirst = false;
	std::list<wxWindow*>::iterator iter;
	if (!focused) {
		iter = windowOrder.begin();
		skipFirst = false;
	}
	else {
		wxWindow *parent = focused->GetParent();
		for (iter = windowOrder.begin(); iter != windowOrder.end(); ++iter) {
			if (*iter == focused || *iter == parent) {
				skipFirst = true;
				break;
			}
		}
		if (iter == windowOrder.end()) {
			iter = windowOrder.begin();
			skipFirst = false;
		}
	}

	FocusNextEnabled(windowOrder, iter, skipFirst, !event.ShiftDown());
}

void CMainFrame::FocusNextEnabled(std::list<wxWindow*>& windowOrder, std::list<wxWindow*>::iterator iter, bool skipFirst, bool forward)
{
	std::list<wxWindow*>::iterator start = iter;

	while (skipFirst || !(*iter)->IsShownOnScreen() || !(*iter)->IsEnabled()) {
		skipFirst = false;
		if (forward) {
			++iter;
			if (iter == windowOrder.end()) {
				iter = windowOrder.begin();
			}
		}
		else {
			if (iter == windowOrder.begin()) {
				iter = windowOrder.end();
			}
			--iter;
		}

		if (iter == start) {
			wxBell();
			return;
		}
	}

	(*iter)->SetFocus();
}

void CMainFrame::RememberSplitterPositions()
{
	CContextControl::_context_controls* controls = m_pContextControl ? m_pContextControl->GetCurrentControls() : 0;
	if (!controls) {
		return;
	}

	auto const positions = controls->GetSplitterPositions();
	std::wstring const posString = fz::sprintf(
		L"%d %d %d %d %d %d",
		// top_pos
		m_pTopSplitter->GetSashPosition(),

		// bottom_height
		m_pBottomSplitter->GetSashPosition(),

		// view_pos
		// Note that we cannot use %f, it is locale-dependent
		static_cast<int>(std::get<0>(positions) * 1000000000),

		// local_pos
		std::get<1>(positions),

		// remote_pos
		std::get<2>(positions),

		// queuelog splitter
		static_cast<int>(m_pQueueLogSplitter->GetRelativeSashPosition() * 1000000000)
	);

	options_.set(OPTION_MAINWINDOW_SPLITTER_POSITION, posString);
}

bool CMainFrame::RestoreSplitterPositions()
{
	if (wxGetKeyState(WXK_SHIFT) && wxGetKeyState(WXK_ALT) && wxGetKeyState(WXK_CONTROL)) {
		return false;
	}

	// top_pos bottom_height view_pos view_height_width local_pos remote_pos
	std::wstring const positions = options_.get_string(OPTION_MAINWINDOW_SPLITTER_POSITION);
	auto tokens = fz::strtok_view(positions, L" ");
	if (tokens.size() < 6) {
		return false;
	}

	int values[6];
	for (size_t i = 0; i < 6; ++i) {
		values[i] = fz::to_integral(tokens[i], std::numeric_limits<int>::min());
		if (values[i] == std::numeric_limits<int>::min()) {
			return false;
		}
	}

	if (m_pTopSplitter) {
		m_pTopSplitter->SetSashPosition(values[0]);
	}
	if (m_pBottomSplitter) {
		m_pBottomSplitter->SetSashPosition(values[1]);
	}

	if (m_pContextControl) {
		double pos = static_cast<double>(values[2]) / 1000000000;
		for (int i = 0; i < m_pContextControl->GetTabCount(); ++i) {
			auto controls = m_pContextControl->GetControlsFromTabIndex(i);
			if (!controls) {
				continue;
			}
			controls->SetSplitterPositions(std::make_tuple(pos, values[3], values[4]));
		}
	}

	double pos = static_cast<double>(values[5]) / 1000000000;
	if (pos >= 0 && pos <= 1 && m_pQueueLogSplitter) {
		m_pQueueLogSplitter->SetRelativeSashPosition(pos);
	}

	return true;
}

void CMainFrame::SetDefaultSplitterPositions()
{
	if (m_pTopSplitter) {
		m_pTopSplitter->SetSashPosition(97);
	}

	if (m_pBottomSplitter) {
		wxSize size = m_pBottomSplitter->GetClientSize();
		int h = size.GetHeight() - 135;
		if (h < 50) {
			h = 50;
		}
		m_pBottomSplitter->SetSashPosition(h);
	}

	if (m_pQueueLogSplitter) {
		m_pQueueLogSplitter->SetSashPosition(0);
	}

	if (m_pContextControl) {
		for (int i = 0; i < m_pContextControl->GetTabCount(); ++i) {
			CContextControl::_context_controls* controls = m_pContextControl->GetControlsFromTabIndex(i);
			if (!controls) {
				continue;
			}
			if (controls->pViewSplitter) {
				controls->pViewSplitter->SetRelativeSashPosition(0.5);
			}
			if (controls->pLocalSplitter) {
				controls->pLocalSplitter->SetRelativeSashPosition(0.4);
			}
			if (controls->pRemoteSplitter) {
				controls->pRemoteSplitter->SetRelativeSashPosition(0.4);
			}
		}
	}
}

void CMainFrame::OnActivate(wxActivateEvent& event)
{
	// According to the wx docs we should do this
	event.Skip();

	if (!event.GetActive()) {
		return;
	}

	if (edit_handler_) {
		edit_handler_->CheckForModifications();
	}

	if (async_request_queue_) {
		async_request_queue_->TriggerProcessing();
	}
}

void CMainFrame::OnToolbarComparison(wxCommandEvent&)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	CComparisonManager* pComparisonManager = pState->GetComparisonManager();
	if (pComparisonManager->IsComparing()) {
		pComparisonManager->ExitComparisonMode();
		return;
	}

	if (!options_.get_int(OPTION_FILEPANE_LAYOUT)) {
		CContextControl::_context_controls* controls = m_pContextControl->GetCurrentControls();
		if (!controls) {
			return;
		}

		if ((controls->pLocalListSearchPanel && controls->pLocalListSearchPanel->IsShown()) || (controls->pRemoteListSearchPanel && controls->pRemoteListSearchPanel->IsShown())) {
			CConditionalDialog dlg(this, CConditionalDialog::quick_search, CConditionalDialog::yesno, options_);
			dlg.SetTitle(_("Directory comparison"));
			dlg.AddText(_("To compare directories quick search must be closed."));
			dlg.AddText(_("Close quick search and continue comparing?"));
			if (!dlg.Run()) {
				return;
			}

			if (controls->pLocalListSearchPanel && controls->pLocalListSearchPanel->IsShown()) {
				controls->pLocalListSearchPanel->Close();
			}

			if (controls->pRemoteListSearchPanel && controls->pRemoteListSearchPanel->IsShown()) {
				controls->pRemoteListSearchPanel->Close();
			}
		}

		if ((controls->pLocalSplitter->IsSplit() && !controls->pRemoteSplitter->IsSplit()) ||
			(!controls->pLocalSplitter->IsSplit() && controls->pRemoteSplitter->IsSplit()))
		{
			CConditionalDialog dlg(this, CConditionalDialog::compare_treeviewmismatch, CConditionalDialog::yesno, options_);
			dlg.SetTitle(_("Directory comparison"));
			dlg.AddText(_("To compare directories, both file lists have to be aligned."));
			dlg.AddText(_("To do this, the directory trees need to be both shown or both hidden."));
			dlg.AddText(_("Show both directory trees and continue comparing?"));
			if (!dlg.Run()) {
				// Needed to restore non-toggle state of button
				pState->NotifyHandlers(STATECHANGE_COMPARISON);
				return;
			}

			ShowDirectoryTree(true, true);
			ShowDirectoryTree(false, true);
		}

		int pos = (controls->pLocalSplitter->GetSashPosition() + controls->pRemoteSplitter->GetSashPosition()) / 2;
		controls->pLocalSplitter->SetSashPosition(pos);
		controls->pRemoteSplitter->SetSashPosition(pos);
	}

	pComparisonManager->CompareListings();
}

void CMainFrame::OnToolbarComparisonDropdown(wxCommandEvent& event)
{
	if (!m_pToolBar) {
		return;
	}

	auto menu = new wxMenu;
    menu->Append(XRCID("ID_TOOLBAR_COMPARISON"), _("&Enable"), wxString(), wxITEM_CHECK);

    menu->AppendSeparator();
	menu->Append(XRCID("ID_COMPARE_SIZE"), _("Compare file&size"), wxString(), wxITEM_RADIO);
	menu->Append(XRCID("ID_COMPARE_DATE"), _("Compare &modification time"), wxString(), wxITEM_RADIO);

    menu->AppendSeparator();
    menu->Append(XRCID("ID_COMPARE_HIDEIDENTICAL"), _("&Hide identical files"), wxString(), wxITEM_CHECK);

	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	CComparisonManager* pComparisonManager = pState->GetComparisonManager();
	menu->FindItem(XRCID("ID_TOOLBAR_COMPARISON"))->Check(pComparisonManager->IsComparing());

	const int mode = options_.get_int(OPTION_COMPARISONMODE);
	if (mode == 0) {
		menu->FindItem(XRCID("ID_COMPARE_SIZE"))->Check();
	}
	else {
		menu->FindItem(XRCID("ID_COMPARE_DATE"))->Check();
	}

	menu->Check(XRCID("ID_COMPARE_HIDEIDENTICAL"), options_.get_int(OPTION_COMPARE_HIDEIDENTICAL) != 0);

	ShowDropdownMenu(menu, m_pToolBar, event);
}

void CMainFrame::ShowDropdownMenu(wxMenu* pMenu, wxToolBar* pToolBar, wxCommandEvent& event)
{
#ifdef EVT_TOOL_DROPDOWN
	if (event.GetEventType() == wxEVT_COMMAND_TOOL_DROPDOWN_CLICKED) {
		pToolBar->SetDropdownMenu(event.GetId(), pMenu);
		event.Skip();
	}
	else
#endif
	{
#ifdef __WXMSW__
		RECT r;
		if (::SendMessage((HWND)pToolBar->GetHandle(), TB_GETITEMRECT, pToolBar->GetToolPos(event.GetId()), (LPARAM)&r)) {
			pToolBar->PopupMenu(pMenu, r.left, r.bottom);
		}
		else
#endif
			pToolBar->PopupMenu(pMenu);

		delete pMenu;
	}
}

void CMainFrame::OnDropdownComparisonMode(wxCommandEvent& event)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	int old_mode = options_.get_int(OPTION_COMPARISONMODE);
	int new_mode = (event.GetId() == XRCID("ID_COMPARE_SIZE")) ? 0 : 1;
	options_.set(OPTION_COMPARISONMODE, new_mode);

	CComparisonManager* pComparisonManager = pState->GetComparisonManager();
	if (old_mode != new_mode && pComparisonManager) {
		pComparisonManager->SetComparisonMode(new_mode);
		if (pComparisonManager->IsComparing()) {
			pComparisonManager->CompareListings();
		}
	}
}

void CMainFrame::OnDropdownComparisonHide(wxCommandEvent&)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	bool old_mode = options_.get_int(OPTION_COMPARE_HIDEIDENTICAL) != 0;
	options_.set(OPTION_COMPARE_HIDEIDENTICAL, old_mode ? 0 : 1);

	CComparisonManager* pComparisonManager = pState->GetComparisonManager();
	if (pComparisonManager) {
		pComparisonManager->SetHideIdentical(old_mode ? 0 : 1);
		if (pComparisonManager->IsComparing()) {
			pComparisonManager->CompareListings();
		}
	}
}

void CMainFrame::ProcessCommandLine()
{
	CCommandLine const* pCommandLine = wxGetApp().GetCommandLine();
	if (!pCommandLine) {
		return;
	}

	std::wstring local;
	if (!(local = pCommandLine->GetOption(CCommandLine::local)).empty()) {

		if (!wxDir::Exists(local)) {
			wxString str = _("Path not found:");
			str += _T("\n") + local;
			wxMessageBoxEx(str, _("Syntax error in command line"));
			return;
		}

		CState *pState = CContextManager::Get()->GetCurrentContext();
		if (pState) {
			pState->SetLocalDir(local);
		}
	}

	std::wstring param = pCommandLine->GetParameter();
	if (!param.empty()) {
		std::wstring error;

		Site site;

		wxString logontype = pCommandLine->GetOption(CCommandLine::logontype);
		if (logontype == _T("ask")) {
			site.SetLogonType(LogonType::ask);
		}
		else if (logontype == _T("interactive")) {
			site.SetLogonType(LogonType::interactive);
		}

		CServerPath path;
		if (!site.ParseUrl(param, 0, std::wstring(), std::wstring(), error, path)) {
			wxString str = _("Parameter not a valid URL");
			str += _T("\n") + error;
			wxMessageBoxEx(error, _("Syntax error in command line"));
		}

		if (options_.get_int(OPTION_DEFAULT_KIOSKMODE) && site.credentials.logonType_ == LogonType::normal) {
			site.SetLogonType(LogonType::ask);
			login_manager_->RememberPassword(site);
		}

		ConnectToSite(site, path);
	}
}

void CMainFrame::ConnectorAutoConnect()
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	// Set the pipe on the engine now that it exists
	if (pState->engine_) {
		pState->engine_->SetConnectorPipe(wxGetApp().GetConnectorPipe());
	}

	// No splitter hacks — let FZConnector use its default layout.

	// Set local directory from --connector-local
	CCommandLine const* pCommandLine = wxGetApp().GetCommandLine();
	if (pCommandLine) {
		std::wstring localDir = pCommandLine->GetOption(CCommandLine::connector_local);
		if (!localDir.empty()) {
			if (!wxDir::Exists(localDir)) {
				wxFileName::Mkdir(localDir, 0777, wxPATH_MKDIR_FULL);
			}
			pState->SetLocalDir(localDir);
		}
	}

	Site site;
	site.server.SetHost(L"connector", 1);
	site.server.SetProtocol(CONNECTOR);
	site.SetLogonType(LogonType::anonymous);
	site.SetName(L"The Connector");

	pState->Connect(site, CServerPath(L"/"));
}

void CMainFrame::OnConnectorSessionOpened(std::wstring const& deviceName, std::wstring const& localDir)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	// Retarget the local pane to the device's log folder if one was supplied.
	if (!localDir.empty()) {
		if (!wxDir::Exists(localDir)) {
			wxFileName::Mkdir(localDir, 0777, wxPATH_MKDIR_FULL);
		}
		pState->SetLocalDir(localDir);
	}

	// Rewrite the active site's display name so the window title reads the
	// device name instead of "The Connector". CState::SetActiveSiteName
	// updates m_site, calls UpdateTitle (which special-cases CONNECTOR to
	// hide the "connector:1" suffix) and notifies STATECHANGE_SERVER.
	if (!deviceName.empty()) {
		pState->SetActiveSiteName(deviceName);
	}

}

namespace {

std::wstring BookmarkDefaultNameFor(std::wstring const& path)
{
	// Use the last non-separator segment of the path as the proposed
	// bookmark name. Falls back to the full path if there's no obvious
	// basename (e.g. drive roots, "/" remote root).
	if (path.empty()) {
		return path;
	}
	auto end = path.find_last_not_of(L"/\\");
	if (end == std::wstring::npos) {
		return path;
	}
	auto start = path.find_last_of(L"/\\", end);
	if (start == std::wstring::npos) {
		return path.substr(0, end + 1);
	}
	return path.substr(start + 1, end - start);
}

std::wstring PromptBookmarkName(wxWindow* parent, std::wstring const& path, bool local)
{
	wxTextEntryDialog dlg(parent,
		local ? _("Name for this local bookmark:") : _("Name for this remote bookmark:"),
		_("Save as bookmark"),
		BookmarkDefaultNameFor(path));
	if (dlg.ShowModal() != wxID_OK) {
		return {};
	}
	return dlg.GetValue().ToStdWstring();
}

} // namespace

void CMainFrame::AddLocalBookmark(std::wstring const& path)
{
	if (path.empty()) {
		return;
	}
	std::wstring const name = PromptBookmarkName(this, path, true);
	if (name.empty()) {
		return;
	}
	size_t const idx = m_local_bookmarks_.Add(name, path);
	if (idx == CBookmarksStore::npos) {
		// Duplicate / too-long name / capacity — fail silently; the store
		// already has this path or is full. Users will figure it out.
		return;
	}
	if (m_pLocalBookmarkPanel) {
		m_pLocalBookmarkPanel->ReloadList();
	}
}

void CMainFrame::AddRemoteBookmark(std::wstring const& path)
{
	if (path.empty()) {
		return;
	}
	std::wstring const name = PromptBookmarkName(this, path, false);
	if (name.empty()) {
		return;
	}
	size_t const idx = m_remote_bookmarks_.Add(name, path);
	if (idx == CBookmarksStore::npos) {
		return;
	}
	if (m_pRemoteBookmarkPanel) {
		m_pRemoteBookmarkPanel->ReloadList();
	}
}

void CMainFrame::ToggleBookmarkPanel(bool local, bool show, bool resize_frame)
{
	CBookmarkPanel* panel = local ? m_pLocalBookmarkPanel : m_pRemoteBookmarkPanel;
	if (!panel) {
		return;
	}
	if (panel->IsShown() == show) {
		return;
	}

	// Resize the frame so the main content keeps its width — the panel
	// occupies *new* space rather than compressing the existing trees
	// and lists. Matches the "extending drawer" behavior the user
	// specifically asked for ("no changes to the internal UI"). Pull
	// the width from the panel's current min size so a sash-resized
	// panel hides/shows at its user-chosen width rather than snapping
	// back to the default. Skipped during startup restore: the saved
	// window geometry already accounts for any visible panels, so
	// growing the frame again would overshoot.
	wxSize const size = GetSize();
	int panel_width = panel->GetMinSize().x;
	if (panel_width <= 0) {
		panel_width = kBookmarkPanelWidth;
	}
	panel->Show(show);
	if (resize_frame) {
		int const delta = show ? panel_width : -panel_width;
		SetSize(size.x + delta, size.y);
	}
	Layout();

	options_.set(local ? OPTION_LOCAL_BOOKMARKS_VISIBLE
		: OPTION_REMOTE_BOOKMARKS_VISIBLE,
		show ? 1 : 0);
}

void CMainFrame::OnNavigateLocalBookmark(std::wstring const& path)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}
	pState->SetLocalDir(path);
}

void CMainFrame::OnNavigateRemoteBookmark(std::wstring const& path)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState || !pState->m_pCommandQueue) {
		return;
	}
	CServerPath server_path(path);
	if (server_path.empty()) {
		return;
	}
	pState->m_pCommandQueue->ProcessCommand(
		new CListCommand(server_path, std::wstring(), 0));
}

void CMainFrame::OnConnectorRemoteStateChanged(std::wstring const& path)
{
	if (path.empty()) {
		return;
	}
	m_connectorPendingRefreshPaths.insert(path);
	m_connectorRefreshTimer.SetOwner(this);
	m_connectorRefreshTimer.Start(kConnectorRefreshDebounceMs, wxTIMER_ONE_SHOT);
}

void CMainFrame::OnConnectorRefreshTimer(wxTimerEvent&)
{
	// Copy + clear accumulated paths under lock-less single-UI-thread
	// assumptions. Every path here was inserted by an earlier UI-thread
	// marshal of a remote_state_changed signal.
	auto paths = std::move(m_connectorPendingRefreshPaths);
	m_connectorPendingRefreshPaths.clear();
	if (paths.empty()) {
		return;
	}

	// For each affected signal path, walk every CState on the same server.
	// If the CState's current remote pane is either the signal path OR an
	// ancestor of it (i.e. the user is viewing a directory whose subtree
	// changed), queue a LIST_FLAG_REFRESH so the pane re-lists authoritatively.
	auto const* states = CContextManager::Get()->GetAllStates();
	if (!states) {
		return;
	}

	for (auto const& path_str : paths) {
		CServerPath const signal_path(path_str);
		if (signal_path.empty()) {
			continue;
		}

		for (auto* state : *states) {
			if (!state || !state->m_pCommandQueue) {
				continue;
			}
			auto const listing = state->GetRemoteDir();
			if (!listing) {
				continue;
			}
			CServerPath const& pane_path = listing->path;
			if (pane_path.empty()) {
				continue;
			}
			// Pane matches if it IS the signal path or is an ancestor of it.
			// Equal-or-ancestor covers the two cases we care about:
			//   - user viewing /a/b, signal /a/b/newdir → refresh /a/b
			//   - user viewing /a/b/newdir, signal /a/b/newdir → refresh it
			bool const equal = (pane_path == signal_path);
			bool const pane_is_ancestor = signal_path.IsSubdirOf(pane_path, false);
			if (!equal && !pane_is_ancestor) {
				continue;
			}
			state->m_pCommandQueue->ProcessCommand(
				new CListCommand(pane_path, std::wstring(), LIST_FLAG_REFRESH));
		}
	}
}

void CMainFrame::OnFilterRightclicked(wxCommandEvent&)
{
	const bool active = CFilterManager::HasActiveFilters();

	CFilterManager::ToggleFilters();

	if (active == CFilterManager::HasActiveFilters()) {
		return;
	}

	CContextManager::Get()->NotifyAllHandlers(STATECHANGE_APPLYFILTER);
}

#ifdef __WXMSW__
WXLRESULT CMainFrame::MSWWindowProc(WXUINT nMsg, WXWPARAM wParam, WXLPARAM lParam)
{
	if (nMsg == WM_DEVICECHANGE) {
		// Let tree control handle device change message
		// They get sent by Windows on adding or removing drive
		// letters

		if (!m_pContextControl) {
			return 0;
		}

		for (int i = 0; i < m_pContextControl->GetTabCount(); ++i) {
			CContextControl::_context_controls* controls = m_pContextControl->GetControlsFromTabIndex(i);
			if (controls && controls->pLocalTreeView) {
				controls->pLocalTreeView->OnDevicechange(wParam, lParam);
			}
		}
		return 0;
	}
	else if (nMsg == WM_DISPLAYCHANGE) {
		// wxDisplay caches the display configuration and does not
		// reset it if the display configuration changes.
		// wxDisplay uses this strange factory design pattern and uses a wxModule
		// to delete the factory on program shutdown.
		//
		// To reset the factory manually in response to WM_DISPLAYCHANGE,
		// create another instance of the module and call its Exit() member.
		// After that, the next call to a wxDisplay will create a new factory and
		// get the new display layout from Windows.
		//
		// Note: Both the factory pattern as well as the dynamic object system
		//	   are perfect example of bad design.
		//
		wxModule* pDisplayModule = (wxModule*)wxCreateDynamicObject(_T("wxDisplayModule"));
		if (pDisplayModule) {
			pDisplayModule->Exit();
			delete pDisplayModule;
		}
	}
	return wxFrame::MSWWindowProc(nMsg, wParam, lParam);
}
#endif

void CMainFrame::OnIconize(wxIconizeEvent& event)
{
	if (!event.IsIconized()) {
		if (m_taskBarIcon) {
			m_taskBarIcon->RemoveIcon();
		}
		Show(true);

		if (async_request_queue_) {
			async_request_queue_->TriggerProcessing();
		}

		return;
	}

	if (!options_.get_int(OPTION_MINIMIZE_TRAY)) {
		return;
	}

	if (!m_taskBarIcon) {
		m_taskBarIcon = new wxTaskBarIcon();
		m_taskBarIcon->Connect(wxEVT_TASKBAR_LEFT_DCLICK, wxTaskBarIconEventHandler(CMainFrame::OnTaskBarClick), 0, this);
		m_taskBarIcon->Connect(wxEVT_TASKBAR_LEFT_UP, wxTaskBarIconEventHandler(CMainFrame::OnTaskBarClick), 0, this);
		m_taskBarIcon->Connect(wxEVT_TASKBAR_RIGHT_UP, wxTaskBarIconEventHandler(CMainFrame::OnTaskBarClick), 0, this);
	}

	bool installed;
	if (!m_taskBarIcon->IsIconInstalled()) {
		installed = m_taskBarIcon->SetIcon(CThemeProvider::GetIcon(_T("ART_FILEZILLA")), GetTitle());
	}
	else {
		installed = true;
	}

	if (installed) {
		Show(false);
	}
}

void CMainFrame::OnTaskBarClick(wxTaskBarIconEvent&)
{
	if (m_taskBarIcon)
		m_taskBarIcon->RemoveIcon();

	Show(true);
	Iconize(false);

	if (async_request_queue_)
		async_request_queue_->TriggerProcessing();
}

void CMainFrame::PostInitialize()
{
	int const startupAction = options_.get_int(OPTION_STARTUP_ACTION);
	bool startupReconnect = startupAction == 2;

	CCommandLine const* pCommandLine = wxGetApp().GetCommandLine();
	if (pCommandLine && pCommandLine->BlocksReconnectAtStartup()) {
		startupReconnect = false;
	}

	if (m_pContextControl && startupReconnect) {
		auto xml = options_.get_xml(OPTION_TAB_DATA);
		pugi::xml_node tabs = xml.child("Tabs");
		int i = 0;
		for (auto tab = tabs.child("Tab"); tab; tab = tab.next_sibling("Tab")) {
			if (tab.attribute("connected").as_int()) {
				auto controls = m_pContextControl->GetControlsFromTabIndex(i);

				if (controls && controls->pState) {
					CState* pState = controls->pState;
					if (pState->IsRemoteConnected() || !pState->IsRemoteIdle()) {
						continue;
					}

					Site site = pState->GetLastSite();
					CServerPath path = pState->GetLastServerPath();
					if (!ConnectToSite(site, path, pState)) {
						break;
					}
				}
			}

			++i;
		}
	}
}

void CMainFrame::OnToggleToolBar(wxCommandEvent& event)
{
	options_.set(OPTION_TOOLBAR_HIDDEN, event.IsChecked() ? 0 : 1);
	CreateMainToolBar();
	if (m_pToolBar) {
		m_pToolBar->UpdateToolbarState();
	}
	HandleResize();
}

void CMainFrame::FixTabOrder()
{
}

void CMainFrame::SetupKeyboardAccelerators()
{
	std::vector<wxAcceleratorEntry> entries;
	for (int i = 0; i < 10; i++) {
		tab_hotkey_ids[i] = wxNewId();
		entries.emplace_back(wxACCEL_CMD, (int)'0' + i, tab_hotkey_ids[i]);
		entries.emplace_back(wxACCEL_ALT, (int)'0' + i, tab_hotkey_ids[i]);
	}
	entries.emplace_back(wxACCEL_CMD | wxACCEL_SHIFT, 'O', m_comparisonToggleAcceleratorId);
	entries.emplace_back(wxACCEL_CMD | wxACCEL_SHIFT, 'I', XRCID("ID_MENU_VIEW_FILTERS"));
	entries.emplace_back(wxACCEL_CMD, WXK_F5, XRCID("ID_REFRESH"));
	wxAcceleratorTable accel(entries.size(), &entries[0]);
	SetAcceleratorTable(accel);
}

void CMainFrame::OnOptionsChanged(watched_options const& options)
{
	if (options.test(OPTION_FILEPANE_LAYOUT) || options.test(OPTION_FILEPANE_SWAP) || options.test(OPTION_MESSAGELOG_POSITION)) {
		UpdateLayout();
	}

	if (options.test(OPTION_ICONS_THEME) || options.test(OPTION_ICONS_SCALE)) {
		CreateMainToolBar();
		if (m_pToolBar) {
			m_pToolBar->UpdateToolbarState();
		}
	}
}
