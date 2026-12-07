#ifndef FILEZILLA_ENGINE_CONNECTOR_SOCKET_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_SOCKET_HEADER

#include "../controlsocket.h"
#include "pipe_client.h"
#include "protocol.h"

#include <nlohmann/json.hpp>
#include <map>
#include <set>
#include <libfilezilla/time.hpp>

using json = nlohmann::json;

struct ConnectorPipeMessageType;
typedef fz::simple_event<ConnectorPipeMessageType, std::string> CConnectorPipeMessageEvent;

struct ConnectorPipeDisconnectType;
typedef fz::simple_event<ConnectorPipeDisconnectType> CConnectorPipeDisconnectEvent;

class CConnectorControlSocket final : public CControlSocket, public IConnectorPipeListener
{
public:
	CConnectorControlSocket(CFZConnectorEnginePrivate& engine);
	virtual ~CConnectorControlSocket();

	virtual void Connect(CServer const& server, Credentials const& credentials) override;
	virtual void List(CServerPath const& path, std::wstring const& subDir, int flags) override;
	virtual void FileTransfer(CFileTransferCommand const& cmd) override;
	virtual void RawCommand(std::wstring const& command) override;
	virtual void Delete(CServerPath const& path, std::vector<std::wstring>&& files) override;
	virtual void RemoveDir(CServerPath const& path, std::wstring const& subDir) override;
	virtual void Mkdir(CServerPath const& path, transfer_flags const& flags) override;
	virtual void Rename(CRenameCommand const& command) override;
	virtual void Chmod(CChmodCommand const& command) override;
	virtual int Disconnect() override;
	virtual void Cancel() override;

	// IConnectorPipeListener — called from pipe reader thread
	void OnConnectorMessage(json const& msg) override;
	void OnConnectorDisconnect() override;

protected:
	virtual bool SetAsyncRequestReply(CAsyncRequestNotification* pNotification) override;
	virtual void operator()(fz::event_base const& ev) override;
	virtual int DoClose(int nErrorCode = FZ_REPLY_DISCONNECTED | FZ_REPLY_ERROR) override;

private:
	IConnectorPipe* GetPipe();

	void OnPipeMessageRaw(std::string const& raw);
	void OnPipeDisconnect();
	void OnPipeMessage(json const& msg);

	void HandleListResult(json const& msg);
	void HandleResult(json const& msg);
	void HandleTransferProgress(json const& msg);
	void HandleTransferDone(json const& msg);
	void HandleOpenSession(json const& msg);
	void HandleSessionState(json const& msg);
	void HandleLog(json const& msg);
	void HandleFileExists(json const& msg);

	// Debounced remote-pane refresh. HandleTransferDone can fire hundreds of
	// times in quick succession during a bulk upload; sending a
	// directory-listing-notification per file floods the engine and has
	// previously caused the pipe to disconnect. Instead each upload updates the
	// cached listing in place, then we collect affected directories, arm a
	// one-shot timer, and flush all pending notifications in a single pass once
	// the burst settles.
	void ScheduleRemoteRefresh(CServerPath const& path);
	void OnRefreshTimer(fz::timer_id id);
	void FlushPendingRefreshes();

	// Releases all per-socket pending state (upload temp files, the
	// pending_requests_ / async_to_transfer_id_ maps, the debounce refresh
	// timer). Idempotent; called from Cancel(), DoClose() and the destructor.
	void AbortPendingRequests();

	CDirectoryListing BuildListing(CServerPath const& path, json const& entries);

	static std::string ToUtf8(std::wstring const& s);
	static std::wstring FromUtf8(std::string const& s);

	std::string session_id_;
	bool is_primary_{false}; // Only the first (browse) socket handles session events

	struct PendingRequest {
		Command command_type;
		CServerPath path;
		std::wstring subdir;
		int flags{};
		// Per-operation coordinates carried so HandleResult can update the
		// directory cache IN PLACE on success (stock-FZ contract) rather than
		// erasing it with InvalidateServer — which would make the subsequent
		// non-primary listing notification a no-op (UI CacheLookup misses,
		// produces a 'failed' listing, CState::SetRemoteDir keeps the stale
		// view). See HandleResult.
		std::vector<std::wstring> files;   // Command::del — files to remove
		std::wstring new_dir;              // Command::mkdir — leaf name created (path = parent pane)
		CServerPath rename_from_path;      // Command::rename
		std::wstring rename_from_name;
		CServerPath rename_to_path;
		std::wstring rename_to_name;
		std::wstring chmod_file;           // Command::chmod — affected file
		std::wstring chmod_perms;          // Command::chmod — new permission string
		std::wstring remote_file;          // Command::transfer (upload) — leaf name landing remotely
		int64_t upload_size{-1};           // Command::transfer (upload) — size for the cache entry
		// Set to the path of a synthesized temp file when the upload source
		// wasn't a real local file (e.g. "Create new file" uses a view_reader
		// with an empty in-memory buffer). Deleted in HandleTransferDone.
		std::wstring temp_upload_path;
		// For Command::transfer, true = upload (changes remote state → schedule
		// pane refresh), false = download.
		bool is_upload{false};
		// Set once the first transfer_progress frame carrying a valid
		// total_size has been consumed and transfer_status_ re-Init'd with
		// the real total. FileTransfer() calls Init(-1, ...) up front
		// because FZ doesn't know the file size; TheConnector does and
		// reports it via transfer_progress.total_size. We only re-init once
		// per transfer — subsequent progress frames just call Update().
		bool total_size_initialized{false};
		// Last cumulative bytes value we received in transfer_progress.
		// The wire protocol carries cumulative bytes but fz's Update()
		// treats its argument as a delta to fetch-add into currentOffset_,
		// so we convert here: delta = bytes - last_progress_bytes.
		// Without this, every progress frame double-counts, the bar fills
		// instantly and the speed-estimate reports absurd TiB/s values
		// (the offset grows roughly quadratically in the number of frames).
		int64_t last_progress_bytes{0};
	};
	std::map<int, PendingRequest> pending_requests_;

	// Maps async request number (from SendAsyncRequest) to the transfer id
	// it belongs to, so file_exists_reply can reference the correct transfer.
	std::map<unsigned int, int> async_to_transfer_id_;

	// Debounced refresh state. Paths affected by transfers that haven't yet
	// been flushed. refresh_timer_ is non-zero while a flush is pending.
	std::set<CServerPath> pending_refresh_paths_;
	fz::timer_id refresh_timer_{};
	static constexpr int kRefreshDebounceMs = 500;
};

// Simple OpData placeholder for non-transfer commands (list, delete, mkdir,
// rmdir, rename, chmod). The op just waits for a response on the pipe; the
// engine sees it as "busy" and re-entry is blocked until we call ResetOperation.
// Do NOT use this for Command::transfer — the base class's ResetOperation
// static_casts transfer ops to CFileTransferOpData. See CConnectorFileTransferOpData
// below.
class CConnectorOpData final : public COpData
{
public:
	explicit CConnectorOpData(Command cmd)
		: COpData(cmd, L"CConnectorOpData")
	{}

	virtual int Send() override { return FZ_REPLY_WOULDBLOCK; }
	virtual int ParseResponse() override { return FZ_REPLY_WOULDBLOCK; }
};

// Transfer-op placeholder. Inherits CFileTransferOpData so the base class's
// ResetOperation static_cast to CFileTransferOpData& hits a real object, and
// LogTransferResultMessage / UpdateCache read valid fields. Without this,
// ResetOperation would read transferInitiated_, remotePath_, remoteFile_ and
// localFileSize_ from memory past the end of a plain CConnectorOpData — UB
// that corrupts the directory cache and silently drops the FZ_REPLY_OK the
// queue is waiting on.
class CConnectorFileTransferOpData final : public CFileTransferOpData
{
public:
	explicit CConnectorFileTransferOpData(CFileTransferCommand const& cmd)
		: CFileTransferOpData(L"CConnectorFileTransferOpData", cmd)
	{
		// Mark transfer as initiated so LogTransferResultMessage logs
		// "File transfer successful" (not "skipped") on FZ_REPLY_OK.
		transferInitiated_ = true;
	}

	virtual int Send() override { return FZ_REPLY_WOULDBLOCK; }
	virtual int ParseResponse() override { return FZ_REPLY_WOULDBLOCK; }
};

#endif
