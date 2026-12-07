#ifndef FILEZILLA_ENGINE_ENGINE_HEADER
#define FILEZILLA_ENGINE_ENGINE_HEADER

#include "commands.h"
#include "notification.h"

#include <functional>

class CAsyncRequestNotification;
class CFZConnectorEngineContext;
class CFZConnectorEnginePrivate;
class CNotification;

class FZC_PUBLIC_SYMBOL CFZConnectorEngine final
{
public:
	// notification_cb is called from unspecified engine-internal thread. Do
	// not call into engine rom it. Use it just to signal the thread that
	// owns the engine.
	CFZConnectorEngine(CFZConnectorEngineContext& engine_context, std::function<void(CFZConnectorEngine*)> const& notification_cb);
	~CFZConnectorEngine();

	CFZConnectorEngine(CFZConnectorEngine const&) = delete;
	CFZConnectorEngine& operator=(CFZConnectorEngine const&) = delete;

	// Execute the given command. See commands.h for a list of the available
	// commands and reply codes.
	int Execute(CCommand const& command);

	// Cancels the current command
	int Cancel();

	bool IsBusy() const;
	bool IsConnected() const;

	// Returns the next pending notification.
	// It is mandatory to call this function until it returns a nullptr each time you
	// get the pending notifications event, or you'll either lose notifications
	// or your memory will fill with pending notifications.
	// See notification.h for details.
	std::unique_ptr<CNotification> GetNextNotification();

	// Sets the reply to the asynchronous request. Takes ownership of the pointer.
	void SetAsyncRequestReply(std::unique_ptr<CAsyncRequestNotification> && pNotification);

	// Get a progress update about the current transfer. changed will be set
	// to true if the data has been updated compared to the last time
	// GetTransferStatus was called.
	CTransferStatus GetTransferStatus(bool &changed);

	int CacheLookup(CServerPath const& path, CDirectoryListing& listing);

	// Set the IPC pipe for Connector mode. Must be called before Execute(CConnectCommand).
	// The engine does not own the pointer — caller must ensure it outlives the engine.
	void SetConnectorPipe(class IConnectorPipe* pipe);

private:
	std::unique_ptr<CFZConnectorEnginePrivate> impl_;
};

#endif
