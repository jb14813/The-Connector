#include "fzconnector.h"
#ifdef _MSC_VER
#pragma hdrstop
#endif
#include "fzconnectorapp.h"
#include "Mainfrm.h"
#include "Options.h"
#include "wrapengine.h"
#include "buildinfo.h"
#include "cmdline.h"
#include "../engine/connector/pipe_client.h"
#include "msgbox.h"
#include "themeprovider.h"
#include "wxfilesystem_blob_handler.h"
#include "../commonui/fz_paths.h"
#include "../include/version.h"
#include <libfilezilla/local_filesys.hpp>
#include <libfilezilla/translate.hpp>
#include <wx/evtloop.h>

#ifdef __WXMSW__
#include <shobjidl.h>
#endif

using namespace std::literals;

#if !defined(__MINGW32__)
IMPLEMENT_APP(CFZConnectorApp)
#else
IMPLEMENT_APP_NO_MAIN(CFZConnectorApp)
#endif

#if !wxUSE_PRINTF_POS_PARAMS
  #error Please build wxWidgets with support for positional arguments.
#endif

CFZConnectorApp::CFZConnectorApp()
{
	m_profile_start = fz::monotonic_clock::now();
	AddStartupProfileRecord("CFZConnectorApp::CFZConnectorApp()"sv);
}

CFZConnectorApp::~CFZConnectorApp()
{
	ShutdownConnectorPipe();
	themeProvider_.reset();
}

namespace {
std::wstring translator(char const* const t)
{
	return wxGetTranslation(t).ToStdWstring();
}

std::wstring translator_pf(char const* const singular, char const* const plural, int64_t n)
{
	// wxGetTranslation does not support 64bit ints on 32bit systems.
	if (n < 0) {
		n = -n;
	}
	return wxGetTranslation(singular, plural, (sizeof(unsigned int) < 8 && n > 1000000000) ? (1000000000 + n % 1000000000) : n).ToStdWstring();
}
}

bool CFZConnectorApp::OnInit()
{
	AddStartupProfileRecord("CFZConnectorApp::OnInit()"sv);

	SetAppDisplayName("FZConnector");

	// Turn off idle events, we don't need them
	wxIdleEvent::SetMode(wxIDLE_PROCESS_SPECIFIED);

	wxUpdateUIEvent::SetMode(wxUPDATE_UI_PROCESS_SPECIFIED);

	fz::set_translators(translator, translator_pf);

#ifdef __WXMSW__
	// Use a Connector-specific AUMID so Windows doesn't group our taskbar
	// entry (or reuse the cached taskbar icon) with any stock FZConnector
	// install on the same machine.
	SetCurrentProcessExplicitAppUserModelID(L"The Connector.FZConnector.v6");
#endif

	//wxSystemOptions is slow, if a value is not set, it keeps querying the environment
	//each and every time...
	wxSystemOptions::SetOption(_T("filesys.no-mimetypesmanager"), 0);
	wxSystemOptions::SetOption(_T("window-default-variant"), _T(""));
#ifdef __WXMSW__
	wxSystemOptions::SetOption(_T("no-maskblt"), 0);
	wxSystemOptions::SetOption(_T("msw.window.no-clip-children"), 0);
	wxSystemOptions::SetOption(_T("msw.font.no-proof-quality"), 0);
	wxSystemOptions::SetOption(_T("msw.remap"), 0);
	wxSystemOptions::SetOption(_T("msw.staticbox.optimized-paint"), 0);
#endif

	int cmdline_result = ProcessCommandLine();
	if (!cmdline_result) {
		return false;
	}

	// Check for Connector IPC mode
	if (m_pCommandLine) {
		connector_pipe_name_ = m_pCommandLine->GetOption(CCommandLine::ipc_pipe);
	}

	if (cmdline_result < 0) {
		if (m_pCommandLine) {
			m_pCommandLine->DisplayUsage();
		}
		return false;
	}

	AddStartupProfileRecord("CFZConnectorApp::OnInit(): Loading options"sv);
	options_ = std::make_unique<COptions>();

#ifndef _DEBUG
	std::wstring v = GetEnv("FZDEBUG");
	if (v != L"1") {
		options_->set(OPTION_LOGGING_DEBUGLEVEL, 0);
		options_->set(OPTION_LOGGING_RAWLISTING, 0);
	}
#endif

	if (!LoadResourceFiles()) {
		return false;
	}

	themeProvider_ = std::make_unique<CThemeProvider>(*options_);

	// Load the text wrapping engine
	m_pWrapEngine = std::make_unique<CWrapEngine>();
	m_pWrapEngine->LoadCache();

	CMainFrame *frame = new CMainFrame(*options_);
	frame->Show(true);
	SetTopWindow(frame);

	frame->ProcessCommandLine();

	// In Connector mode, connect the pipe and auto-connect the engine
	if (!connector_pipe_name_.empty()) {
		connector_pipe_ = std::make_unique<ConnectorPipeClient>();
		if (connector_pipe_->Connect(connector_pipe_name_)) {
			connector_callbacks_ = std::make_shared<ConnectorCallbackGate<CMainFrame>>(frame);
			auto callbacks = connector_callbacks_;

			// Register the session-opened callback BEFORE ConnectorAutoConnect.
			// The reader thread posts through the app-owned handler and never
			// dereferences the borrowed frame. The queued UI callback rechecks
			// the gate after shutdown before touching CMainFrame.
			connector_pipe_->SetSessionOpenedCallback(
				[callbacks](std::wstring const& device, std::wstring const& localDir) {
					callbacks->PostIfOpen([callbacks, device, localDir] {
						wxGetApp().CallAfter([callbacks, device, localDir] {
							if (auto* frame = callbacks->TargetIfOpen()) {
								frame->OnConnectorSessionOpened(device, localDir);
							}
						});
					});
				});

			// Unsolicited remote_state_changed signal (implicit mkdir during
			// upload on TheConnector's side). Fires on pipe reader thread;
			// hop to the UI thread before touching CState / CommandQueue.
			connector_pipe_->SetRemoteStateChangedCallback(
				[callbacks](std::wstring const& path) {
					callbacks->PostIfOpen([callbacks, path] {
						wxGetApp().CallAfter([callbacks, path] {
							if (auto* frame = callbacks->TargetIfOpen()) {
								frame->OnConnectorRemoteStateChanged(path);
							}
						});
					});
				});

			frame->ConnectorAutoConnect();
		}
	}

	ShowStartupProfile();

	return true;
}

int CFZConnectorApp::OnExit()
{
	ShutdownConnectorPipe();
	CContextManager::Get()->NotifyGlobalHandlers(STATECHANGE_QUITNOW);

	options_->Save();

	if (GetMainLoop() && wxEventLoopBase::GetActive() != GetMainLoop()) {
		// There's open dialogs and such and we just have to quit _NOW_.
		// We cannot continue as wx proceeds to destroy all windows, which interacts
		// badly with nested event loops, virtually always causing a crash.
		// I very much prefer clean shutdown but it's impossible in this situation. Sad.
		_exit(0);
	}

	return wxApp::OnExit();
}

void CFZConnectorApp::ShutdownConnectorPipe()
{
	if (connector_callbacks_) {
		// Close first: no reader callback can begin posting after this returns,
		// and UI work already queued through the app will observe a null target.
		connector_callbacks_->Close();
	}

	if (connector_pipe_) {
		// Join both pipe threads while the app is alive, then release callbacks
		// that capture the shared gate. Disconnect and callback setters are
		// idempotent, so OnClose/OnExit/destructor fallbacks may all call here.
		connector_pipe_->Disconnect();
		connector_pipe_->SetSessionOpenedCallback({});
		connector_pipe_->SetRemoteStateChangedCallback({});
	}

	connector_callbacks_.reset();
}

bool CFZConnectorApp::LoadResourceFiles()
{
	AddStartupProfileRecord("CFZConnectorApp::LoadResourceFiles"sv);
	m_resourceDir = GetFZDataDir({L"resources/defaultfilters.xml"}, L"share/filezilla");

	wxImage::AddHandler(new wxPNGHandler());

	if (m_resourceDir.empty()) {
		wxString msg = _("Could not find FZConnector resource files.\nYou can specify the data directory of FZConnector by setting the FZ_DATADIR environment variable.");
		wxMessageBoxEx(msg, _("FZConnector Error"), wxOK | wxICON_ERROR);
		return false;
	}
	else {
		m_resourceDir.AddSegment(_T("resources"));
	}

	// Useful for XRC files with embedded image data.
	wxFileSystem::AddHandler(new wxFileSystemBlobHandler);

	return true;
}

#if wxUSE_DEBUGREPORT && wxUSE_ON_FATAL_EXCEPTION
void CFZConnectorApp::OnFatalException()
{
}
#endif

void CFZConnectorApp::DisplayEncodingWarning()
{
	static bool displayedEncodingWarning = false;
	if (displayedEncodingWarning) {
		return;
	}

	displayedEncodingWarning = true;

	wxMessageBoxEx(_("A local filename could not be decoded.\nPlease make sure the LC_CTYPE (or LC_ALL) environment variable is set correctly.\nUnless you fix this problem, files might be missing in the file listings.\nNo further warning will be displayed this session."), _("Character encoding issue"), wxICON_EXCLAMATION);
}

CWrapEngine* CFZConnectorApp::GetWrapEngine()
{
	return m_pWrapEngine.get();
}

#ifdef __WXMSW__
extern "C" BOOL CALLBACK EnumWindowCallback(HWND hwnd, LPARAM)
{
	HWND child = FindWindowEx(hwnd, 0, 0, _T("FZConnector process identificator 3919DB0A-082D-4560-8E2F-381A35969FB4"));
	if (child) {
		::PostMessage(hwnd, WM_ENDSESSION, (WPARAM)TRUE, (LPARAM)ENDSESSION_LOGOFF);
	}

	return TRUE;
}
#endif

int CFZConnectorApp::ProcessCommandLine()
{
	AddStartupProfileRecord("CFZConnectorApp::ProcessCommandLine"sv);
	m_pCommandLine = std::make_unique<CCommandLine>(argc, argv);
	int res = m_pCommandLine->Parse() ? 1 : -1;

	if (res > 0) {
		if (m_pCommandLine->HasSwitch(CCommandLine::close)) {
#ifdef __WXMSW__
			EnumWindows((WNDENUMPROC)EnumWindowCallback, 0);
#endif
			return 0;
		}

		if (m_pCommandLine->HasSwitch(CCommandLine::version)) {
			wxString out = wxString::Format(_T("FZConnector %s"), GetFZConnectorVersion());
			out += _T(", compiled on ") + CBuildInfo::GetBuildDateString();

			printf("%s\n", (const char*)out.mb_str());
			return 0;
		}
	}

	return res;
}

void CFZConnectorApp::AddStartupProfileRecord(std::string_view const& msg)
{
	if (!m_profile_start) {
		return;
	}

	m_startupProfile.emplace_back(fz::monotonic_clock::now(), msg);
}

void CFZConnectorApp::ShowStartupProfile()
{
	if (m_profile_start && m_pCommandLine && m_pCommandLine->HasSwitch(CCommandLine::debug_startup)) {
		AddStartupProfileRecord("CFZConnectorApp::ShowStartupProfile"sv);
		wxString msg = _T("Profile:\n");

		size_t const max_digits = fz::to_string((m_startupProfile.back().first - m_profile_start).get_milliseconds()).size();

		int64_t prev{};
		for (auto const& p : m_startupProfile) {
			auto const diff = p.first - m_profile_start;
			auto absolute = std::to_wstring(diff.get_milliseconds());
			if (absolute.size() < max_digits) {
				msg.append(max_digits - absolute.size(), wchar_t(0x2007)); // FIGURE SPACE
			}
			msg += absolute;
			msg += L" ";

			auto relative = std::to_wstring(diff.get_milliseconds() - prev);
			if (relative.size() < max_digits) {
				msg.append(max_digits - relative.size(), wchar_t(0x2007)); // FIGURE SPACE
			}
			msg += relative;
			msg += L" ";

			msg += fz::to_wstring(p.second);
			msg += L"\n";

			prev = diff.get_milliseconds();
		}
		wxMessageBoxEx(msg);
	}

	m_profile_start = fz::monotonic_clock();
	m_startupProfile.clear();
}

std::wstring CFZConnectorApp::GetSettingsFile(std::wstring const& name) const
{
	return options_->get_string(OPTION_DEFAULT_SETTINGSDIR) + name + _T(".xml");
}

#if defined(__MINGW32__)
extern "C" {
__declspec(dllexport) // This forces ld to not strip relocations so that ASLR can work on MSW.
int WINAPI WinMain(HINSTANCE hInstance, HINSTANCE hPrevInstance, LPSTR, int nCmdShow)
{
	wxDISABLE_DEBUG_SUPPORT();
	return wxEntry(hInstance, hPrevInstance, NULL, nCmdShow);
}
}
#endif

