#include "controlsocket.h"
#include "directorycache.h"
#include "engineprivate.h"
#include "fzconnector.h"

CFZConnectorEngine::CFZConnectorEngine(CFZConnectorEngineContext& engine_context, std::function<void(CFZConnectorEngine*)> const& cb)
	: impl_(std::make_unique<CFZConnectorEnginePrivate>(engine_context, *this, cb))
{
}

CFZConnectorEngine::~CFZConnectorEngine()
{
	if (impl_) {
		impl_->shutdown();
		impl_.reset();
	}
}

int CFZConnectorEngine::Execute(const CCommand &command)
{
	return impl_->Execute(command);
}

std::unique_ptr<CNotification> CFZConnectorEngine::GetNextNotification()
{
	return impl_->GetNextNotification();
}

void CFZConnectorEngine::SetAsyncRequestReply(std::unique_ptr<CAsyncRequestNotification> && pNotification)
{
	impl_->SetAsyncRequestReply(std::move(pNotification));
}

CTransferStatus CFZConnectorEngine::GetTransferStatus(bool &changed)
{
	return impl_->GetTransferStatus(changed);
}

int CFZConnectorEngine::CacheLookup(const CServerPath& path, CDirectoryListing& listing)
{
	return impl_->CacheLookup(path, listing);
}

void CFZConnectorEngine::SetConnectorPipe(IConnectorPipe* pipe)
{
	impl_->GetContext().connector_pipe_ = pipe;
}

int CFZConnectorEngine::Cancel()
{
	return impl_->Cancel();
}

bool CFZConnectorEngine::IsBusy() const
{
	return impl_->IsBusy();
}

bool CFZConnectorEngine::IsConnected() const
{
	return impl_->IsConnected();
}
