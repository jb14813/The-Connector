#ifndef FILEZILLA_INTERFACE_POWER_MANAGEMENT_HEADER
#define FILEZILLA_INTERFACE_POWER_MANAGEMENT_HEADER

// This simple class prevents the system from entering idle sleep
// while FZConnector is busy

#include "state.h"

class CMainFrame;

class CPowerManagement final : protected CGlobalStateEventHandler
{
public:
	static void Create(CMainFrame* pMainFrame);
	static void Destroy();

	static bool IsSupported();
protected:
	CPowerManagement(CMainFrame* pMainFrame);
	virtual ~CPowerManagement();

	static CPowerManagement* m_pPowerManagement;

	virtual void OnStateChange(CState* pState, t_statechange_notifications notification, std::wstring const& data, void const* data2) override;

	void DoSetBusy();
	void DoSetIdle();

	bool m_busy;

	CMainFrame* m_pMainFrame;
};

#endif
