#include "fzconnector.h"
#include "power_management.h"
#include "Mainfrm.h"
#include "Options.h"
#include "queue.h"

CPowerManagement* CPowerManagement::m_pPowerManagement = 0;

void CPowerManagement::Create(CMainFrame* pMainFrame)
{
	if (!m_pPowerManagement) {
		m_pPowerManagement = new CPowerManagement(pMainFrame);
	}
}

void CPowerManagement::Destroy()
{
	delete m_pPowerManagement;
	m_pPowerManagement = 0;
}

CPowerManagement::CPowerManagement(CMainFrame* pMainFrame)
{
	m_pMainFrame = pMainFrame;

	CContextManager::Get()->RegisterHandler(this, STATECHANGE_QUEUEPROCESSING, false);
	CContextManager::Get()->RegisterHandler(this, STATECHANGE_REMOTE_IDLE, false);

	m_busy = false;
}

CPowerManagement::~CPowerManagement()
{
	DoSetIdle();
}

void CPowerManagement::OnStateChange(CState*, t_statechange_notifications, std::wstring const&, void const*)
{
	auto const queue = m_pMainFrame->GetQueue();
	if (queue && queue->IsActive()) {
		DoSetBusy();
		return;
	}

	const std::vector<CState*> *states = CContextManager::Get()->GetAllStates();
	for (std::vector<CState*>::const_iterator iter = states->begin(); iter != states->end(); ++iter) {
		if (!(*iter)->IsRemoteIdle()) {
			DoSetBusy();
			return;
		}
	}

	DoSetIdle();
}

void CPowerManagement::DoSetBusy()
{
	if (m_busy) {
		return;
	}

	if (!COptions::Get()->get_int(OPTION_PREVENT_IDLESLEEP)) {
		return;
	}

	m_busy = true;

	SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
}

void CPowerManagement::DoSetIdle()
{
	if (!m_busy) {
		return;
	}
	m_busy = false;

	SetThreadExecutionState(ES_CONTINUOUS);
}

bool CPowerManagement::IsSupported()
{
	return true;
}
