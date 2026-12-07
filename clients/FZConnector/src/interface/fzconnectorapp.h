#ifndef FILEZILLA_INTERFACE_FILEZILLAAPP_HEADER
#define FILEZILLA_INTERFACE_FILEZILLAAPP_HEADER

#include "../include/local_path.h"
#include "../include/engine_options.h"
#include "connector_callback_gate.h"

#include <vector>
#include <memory>

class CCommandLine;
class CMainFrame;
class ConnectorPipeClient;
class COptions;
class CThemeProvider;
class CWrapEngine;

class CFZConnectorApp : public wxApp
{
public:
	CFZConnectorApp();
	virtual ~CFZConnectorApp();

	virtual bool OnInit();
	virtual int OnExit();
	void ShutdownConnectorPipe();

	// Always (back)slash-terminated
	CLocalPath GetResourceDir() const { return m_resourceDir; }
	CLocalPath GetLocalesDir() const { return CLocalPath(); }

	std::wstring GetSettingsFile(std::wstring const& name) const;

	// Locale catalog loading was removed along with the locales/ subtree.
	// These stubs are kept for the few call sites (e.g. wrapengine) that
	// still query the active language for layout-cache keys and CJK
	// word-wrapping heuristics.
	int GetCurrentLanguage() const { return wxLANGUAGE_ENGLISH; }
	wxString GetCurrentLanguageCode() const { return wxString(); }

	void DisplayEncodingWarning();

	CWrapEngine* GetWrapEngine();

	const CCommandLine* GetCommandLine() const { return m_pCommandLine.get(); }

	void ShowStartupProfile();
	void AddStartupProfileRecord(std::string_view const& msg);

protected:
	bool LoadResourceFiles();
	int ProcessCommandLine();

	CLocalPath m_resourceDir;

#if wxUSE_DEBUGREPORT && wxUSE_ON_FATAL_EXCEPTION
	virtual void OnFatalException();
#endif

	std::unique_ptr<COptions> options_;
	std::unique_ptr<CWrapEngine> m_pWrapEngine;

	std::unique_ptr<CCommandLine> m_pCommandLine;

	fz::monotonic_clock m_profile_start;
	std::vector<std::pair<fz::monotonic_clock, std::string>> m_startupProfile;

	std::unique_ptr<CThemeProvider> themeProvider_;

	// Connector IPC
	std::unique_ptr<ConnectorPipeClient> connector_pipe_;
	std::shared_ptr<ConnectorCallbackGate<CMainFrame>> connector_callbacks_;
	std::wstring connector_pipe_name_;
public:
	ConnectorPipeClient* GetConnectorPipe() const { return connector_pipe_.get(); }
	bool IsConnectorMode() const { return !connector_pipe_name_.empty(); }
};

DECLARE_APP(CFZConnectorApp)

#endif
