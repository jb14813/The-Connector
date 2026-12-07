#include "fzconnector.h"
#include "context_control.h"
#include "listingcomparison.h"
#include "Mainfrm.h"
#include "menu_bar.h"
#include "Options.h"
#include "QueueView.h"
#include "state.h"

BEGIN_EVENT_TABLE(CMenuBar, wxMenuBar)
EVT_MENU(wxID_ANY, CMenuBar::OnMenuEvent)
END_EVENT_TABLE()

CMenuBar::CMenuBar(CMainFrame& mainFrame, COptions& options)
	: COptionChangeEventHandler(this)
	, mainFrame_(mainFrame)
	, options_(options)
{
	wxMenu* file = new wxMenu;
	Append(file, _("&File"));

	wxAcceleratorEntry accel;

	accel.FromString(L"CTRL+E");
	file->Append(XRCID("ID_MENU_FILE_EDITED"), _("S&how files currently being edited..."))->SetAccel(&accel);
	file->AppendSeparator();
	accel.FromString(L"CTRL+Q");
	file->Append(XRCID("wxID_EXIT"), _("E&xit"), _("Close FZConnector"))->SetAccel(&accel);


	wxMenu* edit = new wxMenu;
	Append(edit, _("&Edit"));
	edit->Append(XRCID("wxID_PREFERENCES"), _("&Settings..."), _("Open settings"));

	wxMenu* view = new wxMenu;
	Append(view, _("&View"));
	accel.FromString(L"F5");
	view->Append(XRCID("ID_REFRESH"), _("&Refresh"))->SetAccel(&accel);
	view->AppendSeparator();
	accel.FromString(L"Ctrl+I");
	view->Append(XRCID("ID_MENU_VIEW_FILTERS"), _("Directory listing &filters..."))->SetAccel(&accel);

	wxMenu* comparison = new wxMenu;
	view->AppendSubMenu(comparison, _("&Directory comparison"));

	accel.FromString(L"CTRL+O");
	comparison->Append(XRCID("ID_TOOLBAR_COMPARISON"), _("&Enable"), L"", wxITEM_CHECK)->SetAccel(&accel);
	comparison->AppendSeparator();
	comparison->Append(XRCID("ID_COMPARE_SIZE"), _("Compare file&size"), L"", wxITEM_RADIO);
	comparison->Append(XRCID("ID_COMPARE_DATE"), _("Compare &modification time"), L"", wxITEM_RADIO);
	comparison->AppendSeparator();
	comparison->Append(XRCID("ID_COMPARE_HIDEIDENTICAL"), _("&Hide identical files"), L"", wxITEM_CHECK);

	view->Append(XRCID("ID_MENU_VIEW_FILELISTSTATUSBAR"), _("Filelist status &bars"), L"", wxITEM_CHECK);
	view->AppendSeparator();
	view->Append(XRCID("ID_VIEW_TOOLBAR"), _("T&oolbar"), L"", wxITEM_CHECK);
	view->Append(XRCID("ID_VIEW_MESSAGELOG"), _("&Message log"), L"", wxITEM_CHECK);
	view->Append(XRCID("ID_VIEW_LOCALTREE"), _("&Local directory tree"), L"", wxITEM_CHECK);
	view->Append(XRCID("ID_VIEW_REMOTETREE"), _("R&emote directory tree"), L"", wxITEM_CHECK);
	view->Append(XRCID("ID_VIEW_QUEUE"), _("&Transfer queue"), L"", wxITEM_CHECK);
	view->AppendSeparator();
	accel.FromString(L"Ctrl+Shift+L");
	view->Append(XRCID("ID_VIEW_LOCAL_BOOKMARKS"), _("Local &bookmarks"), L"", wxITEM_CHECK)->SetAccel(&accel);
	accel.FromString(L"Ctrl+Shift+R");
	view->Append(XRCID("ID_VIEW_REMOTE_BOOKMARKS"), _("Remote b&ookmarks"), L"", wxITEM_CHECK)->SetAccel(&accel);

	wxMenu* transfer = new wxMenu;
	Append(transfer, _("&Transfer"));

	accel.FromString(L"CTRL+P");
	transfer->Append(XRCID("ID_MENU_TRANSFER_PROCESSQUEUE"), _("Process &Queue"), L"", wxITEM_CHECK)->SetAccel(&accel);
	transfer->AppendSeparator();
	transfer->Append(XRCID("ID_MENU_TRANSFER_FILEEXISTS"), _("&Default file exists action..."));

	if (options_.get_int(OPTION_DEBUG_MENU)) {
		wxMenu* debug = new wxMenu;
		debug->Append(XRCID("ID_CLEARCACHE_LAYOUT"), _("Clear &layout cache"));
		debug->Append(XRCID("ID_CIPHERS"), _("&TLS Ciphers"), _("Shows available TLS ciphers"));
		Append(debug, _("&Debug"));
	}

	int mode = options_.get_int(OPTION_COMPARISONMODE);
	if (mode != 1) {
		Check(XRCID("ID_COMPARE_SIZE"), true);
	}
	else {
		Check(XRCID("ID_COMPARE_DATE"), true);
	}

	Check(XRCID("ID_COMPARE_HIDEIDENTICAL"), options_.get_int(OPTION_COMPARE_HIDEIDENTICAL) != 0);
	Check(XRCID("ID_VIEW_TOOLBAR"), options_.get_int(OPTION_TOOLBAR_HIDDEN) == 0);
	Check(XRCID("ID_VIEW_MESSAGELOG"), options_.get_int(OPTION_SHOW_MESSAGELOG) != 0);
	Check(XRCID("ID_VIEW_QUEUE"), options_.get_int(OPTION_SHOW_QUEUE) != 0);
	Check(XRCID("ID_VIEW_LOCALTREE"), options_.get_int(OPTION_SHOW_TREE_LOCAL) != 0);
	Check(XRCID("ID_VIEW_REMOTETREE"), options_.get_int(OPTION_SHOW_TREE_REMOTE) != 0);
	Check(XRCID("ID_MENU_VIEW_FILELISTSTATUSBAR"), options_.get_int(OPTION_FILELIST_STATUSBAR) != 0);

	if (options_.get_int(OPTION_MESSAGELOG_POSITION) == 2) {
		HideItem(XRCID("ID_VIEW_MESSAGELOG"));
	}

	UpdateMenubarState();

	mainFrame_.Connect(wxEVT_COMMAND_MENU_SELECTED, wxCommandEventHandler(CMenuBar::OnMenuEvent), 0, this);

	CContextManager::Get()->RegisterHandler(this, STATECHANGE_REMOTE_IDLE, true);
	CContextManager::Get()->RegisterHandler(this, STATECHANGE_SERVER, true);
	CContextManager::Get()->RegisterHandler(this, STATECHANGE_SYNC_BROWSE, true);
	CContextManager::Get()->RegisterHandler(this, STATECHANGE_COMPARISON, true);

	CContextManager::Get()->RegisterHandler(this, STATECHANGE_QUEUEPROCESSING, false);
	CContextManager::Get()->RegisterHandler(this, STATECHANGE_CHANGEDCONTEXT, false);

	options_.watch(OPTION_ASCIIBINARY, this);
	options_.watch(OPTION_TOOLBAR_HIDDEN, this);
	options_.watch(OPTION_SHOW_MESSAGELOG, this);
	options_.watch(OPTION_SHOW_QUEUE, this);
	options_.watch(OPTION_SHOW_TREE_LOCAL, this);
	options_.watch(OPTION_SHOW_TREE_REMOTE, this);
	options_.watch(OPTION_MESSAGELOG_POSITION, this);
	options_.watch(OPTION_COMPARISONMODE, this);
	options_.watch(OPTION_COMPARE_HIDEIDENTICAL, this);
}

CMenuBar::~CMenuBar()
{
	options_.unwatch_all(this);

	for (auto hidden_menu : m_hidden_items) {
		for (auto hidden_item : hidden_menu.second) {
			delete hidden_item.second;
		}
	}

	mainFrame_.Disconnect(wxEVT_COMMAND_MENU_SELECTED, wxCommandEventHandler(CMenuBar::OnMenuEvent), 0, this);
}

void CMenuBar::OnMenuEvent(wxCommandEvent& event)
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	event.Skip();
}

void CMenuBar::OnStateChange(CState* pState, t_statechange_notifications notification, std::wstring const&, const void*)
{
	switch (notification)
	{
	case STATECHANGE_CHANGEDCONTEXT:
		UpdateMenubarState();
		break;
	case STATECHANGE_SERVER:
	case STATECHANGE_REMOTE_IDLE:
		UpdateMenubarState();
		break;
	case STATECHANGE_QUEUEPROCESSING:
		{
			const bool check = mainFrame_.GetQueue() && mainFrame_.GetQueue()->IsActive() != 0;
			Check(XRCID("ID_MENU_TRANSFER_PROCESSQUEUE"), check);
		}
		break;
	case STATECHANGE_COMPARISON:
		{
			bool is_comparing = pState && pState->GetComparisonManager()->IsComparing();
			Check(XRCID("ID_TOOLBAR_COMPARISON"), is_comparing);
		}
		break;
	default:
		break;
	}
}

void CMenuBar::OnOptionsChanged(watched_options const& options)
{
	if (options.test(OPTION_SHOW_TREE_LOCAL)) {
		Check(XRCID("ID_VIEW_LOCALTREE"), options_.get_int(OPTION_SHOW_TREE_LOCAL) != 0);
	}
	if (options.test(OPTION_SHOW_TREE_REMOTE)) {
		Check(XRCID("ID_VIEW_REMOTETREE"), options_.get_int(OPTION_SHOW_TREE_REMOTE) != 0);
	}
	if (options.test(OPTION_TOOLBAR_HIDDEN)) {
		Check(XRCID("ID_VIEW_TOOLBAR"), options_.get_int(OPTION_TOOLBAR_HIDDEN) == 0);
	}
	if (options.test(OPTION_SHOW_MESSAGELOG)) {
		Check(XRCID("ID_VIEW_MESSAGELOG"), options_.get_int(OPTION_SHOW_MESSAGELOG) != 0);
	}
	if (options.test(OPTION_SHOW_QUEUE)) {
		Check(XRCID("ID_VIEW_QUEUE"), options_.get_int(OPTION_SHOW_QUEUE) != 0);
	}
	if (options.test(OPTION_COMPARE_HIDEIDENTICAL)) {
		Check(XRCID("ID_COMPARE_HIDEIDENTICAL"), options_.get_int(OPTION_COMPARE_HIDEIDENTICAL) != 0);
	}
	if (options.test(OPTION_COMPARISONMODE)) {
		if (options_.get_int(OPTION_COMPARISONMODE) != 1) {
			Check(XRCID("ID_COMPARE_SIZE"), true);
		}
		else {
			Check(XRCID("ID_COMPARE_DATE"), true);
		}
	}
	if (options.test(OPTION_MESSAGELOG_POSITION)) {
		if (options_.get_int(OPTION_MESSAGELOG_POSITION) == 2) {
			HideItem(XRCID("ID_VIEW_MESSAGELOG"));
		}
		else {
			ShowItem(XRCID("ID_VIEW_MESSAGELOG"));
			Check(XRCID("ID_VIEW_MESSAGELOG"), options_.get_int(OPTION_SHOW_MESSAGELOG) != 0);
		}
	}
}

void CMenuBar::UpdateMenubarState()
{
	CState* pState = CContextManager::Get()->GetCurrentContext();
	if (!pState) {
		return;
	}

	// ID_CANCEL is toolbar-only after wave 9 (Server menu deleted). The
	// toolbar's EnableTool handles its own state; calling Enable() on the
	// menu bar for an XRCID with no matching menu item fires a wxWidgets
	// assert in menucmn.cpp:1072.
	Check(XRCID("ID_TOOLBAR_COMPARISON"), pState->GetComparisonManager()->IsComparing());
}

bool CMenuBar::ShowItem(int id)
{
	for (auto menu_iter = m_hidden_items.begin(); menu_iter != m_hidden_items.end(); ++menu_iter) {
		int offset = 0;

		for (auto iter = menu_iter->second.begin(); iter != menu_iter->second.end(); ++iter) {
			if (iter->second->GetId() != id) {
				offset++;
				continue;
			}

			menu_iter->first->Insert(iter->first - offset, iter->second);
			menu_iter->second.erase(iter);
			if (menu_iter->second.empty()) {
				m_hidden_items.erase(menu_iter);
			}

			return true;
		}
	}
	return false;
}

bool CMenuBar::HideItem(int id)
{
	wxMenu* pMenu = 0;
	wxMenuItem* pItem = FindItem(id, &pMenu);
	if (!pItem || !pMenu) {
		return false;
	}

	size_t pos;
	pItem = pMenu->FindChildItem(id, &pos);
	if (!pItem) {
		return false;
	}

	pMenu->Remove(pItem);

	auto menu_iter = m_hidden_items.insert(std::make_pair(pMenu, std::map<int, wxMenuItem*>())).first;

	for (auto iter = menu_iter->second.begin(); iter != menu_iter->second.end(); ++iter) {
		if (iter->first > static_cast<int>(pos)) {
			break;
		}

		pos++;
	}

	menu_iter->second[static_cast<int>(pos)] = pItem;

	return true;
}
