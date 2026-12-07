#include "fzconnector.h"

CNotification::CNotification(NotificationId id)
	: id_(id)
{
}

CDirectoryListingNotification::CDirectoryListingNotification(CServerPath const& path, bool const primary, bool const failed)
	: primary_(primary), m_failed(failed), m_path(path)
{
}

CAsyncRequestNotification::CAsyncRequestNotification(RequestId id)
	: req_id_(id)
{
}

bool CAsyncRequestNotification::IsPending() const
{
	return requestNumber_.lock().operator bool();
}

CTransferStatusNotification::CTransferStatusNotification(CTransferStatus const& status)
	: status_(status)
{
}

CTransferStatus const& CTransferStatusNotification::GetStatus() const
{
	return status_;
}
