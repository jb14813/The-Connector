#ifndef FILEZILLA_INTERFACE_ASYNCREQUESTQUEUE_HEADER
#define FILEZILLA_INTERFACE_ASYNCREQUESTQUEUE_HEADER

#include "context_control.h"

#include <wx/timer.h>

#include <list>

class COptionsBase;
class CQueueView;
class TimeFormatter;

class CAsyncRequestQueue final : public wxEvtHandler, protected CGlobalStateEventHandler
{
public:
	CAsyncRequestQueue(wxTopLevelWindow * parent, COptionsBase & options, TimeFormatter & time_formatter);
	~CAsyncRequestQueue();

	bool AddRequest(CFZConnectorEngine *pEngine, std::unique_ptr<CAsyncRequestNotification> && pNotification);
	void ClearPending(CFZConnectorEngine const* const pEngine);
	void RecheckDefaults();

	void SetQueue(CQueueView *pQueue);

	void TriggerProcessing();

protected:
	virtual void OnStateChange(CState* pState, t_statechange_notifications notification, std::wstring const&, const void*) override;

	// Returns false if main window doesn't have focus or is minimized.
	// Request attention if needed
	bool CheckWindowState();

	wxTopLevelWindow *parent_{};
	CQueueView *m_pQueueView{};

	COptionsBase & options_;
	TimeFormatter & time_formatter_;

	bool ProcessNextRequest();
	bool ProcessDefaults(CFZConnectorEngine *pEngine, std::unique_ptr<CAsyncRequestNotification> & pNotification);

	struct t_queueEntry
	{
		t_queueEntry(CFZConnectorEngine *e, std::unique_ptr<CAsyncRequestNotification>&& n)
			: pEngine(e)
			, pNotification(std::move(n))
		{
		}

		bool IsPending() const
		{
			return pEngine && pNotification && pNotification->IsPending();
		}

		CFZConnectorEngine *pEngine{};
		std::unique_ptr<CAsyncRequestNotification> pNotification;
	};
	std::list<t_queueEntry> m_requestList;

	bool ProcessFileExistsNotification(t_queueEntry &entry);

	void SendReply(t_queueEntry & entry);

	DECLARE_EVENT_TABLE()
	void OnProcessQueue(wxCommandEvent &event);
	void OnTimer(wxTimerEvent& event);

	// Reentrancy guard
	bool m_inside_request{};

	wxTimer m_timer;
};

#endif
