#include "../fzconnector.h"
#include "connector_socket.h"
#include "../engineprivate.h"
#include "../directorycache.h"

#include <libfilezilla/format.hpp>
#include <libfilezilla/local_filesys.hpp>
#include <libfilezilla/util.hpp>

#include <atomic>
#include <filesystem>
#include <fstream>

static std::atomic<bool> g_has_primary{false};

CConnectorControlSocket::CConnectorControlSocket(CFZConnectorEnginePrivate& engine)
	: CControlSocket(engine)
{
	// First socket created becomes the primary (browse engine).
	// Queue engine sockets are non-primary and ignore broadcast messages.
	if (!g_has_primary.exchange(true)) {
		is_primary_ = true;
	}
	// Listener registration is deferred to Connect() — registering here
	// AND in Connect() would double-register the same pointer, causing
	// every broadcast (log, open_session, welcome) to be dispatched twice.
}

CConnectorControlSocket::~CConnectorControlSocket()
{
	// Stop the refresh timer and free pending state (temp files, maps) before
	// detaching from the event loop.
	AbortPendingRequests();
	remove_handler();
	auto* pipe = GetPipe();
	if (pipe) {
		pipe->UnregisterListener(this);
	}
	if (is_primary_) {
		g_has_primary = false;
	}
}

// IConnectorPipeListener — called from the pipe reader thread.
// Marshal to the engine event loop thread.
void CConnectorControlSocket::OnConnectorMessage(json const& msg)
{
	std::string raw = msg.dump();
	send_event<CConnectorPipeMessageEvent>(std::move(raw));
}

void CConnectorControlSocket::OnConnectorDisconnect()
{
	send_event<CConnectorPipeDisconnectEvent>();
}

void CConnectorControlSocket::operator()(fz::event_base const& ev)
{
	if (fz::dispatch<CConnectorPipeMessageEvent>(ev, this, &CConnectorControlSocket::OnPipeMessageRaw)) {
		return;
	}
	if (fz::dispatch<CConnectorPipeDisconnectEvent>(ev, this, &CConnectorControlSocket::OnPipeDisconnect)) {
		return;
	}
	// Intercept timer events so we can route our debounced-refresh timer to
	// OnRefreshTimer. Non-matching ids are forwarded to the base watchdog.
	if (fz::dispatch<fz::timer_event>(ev, this, &CConnectorControlSocket::OnRefreshTimer)) {
		return;
	}
	CControlSocket::operator()(ev);
}

IConnectorPipe* CConnectorControlSocket::GetPipe()
{
	return engine_.GetContext().connector_pipe_;
}

void CConnectorControlSocket::OnPipeMessageRaw(std::string const& raw)
{
	try {
		json msg = json::parse(raw);
		OnPipeMessage(msg);
	}
	catch (json::exception const& e) {
		// Catch the whole nlohmann hierarchy (type_error as well as parse_error):
		// a wrong-typed field from TheConnector must not throw out of the engine
		// event-loop thread and terminate the process.
		log(logmsg::error, L"Connector: bad JSON from pipe: %s", FromUtf8(e.what()));
	}
}

void CConnectorControlSocket::OnPipeDisconnect()
{
	log(logmsg::error, L"Connector: pipe disconnected");
	DoClose(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
}

int CConnectorControlSocket::DoClose(int nErrorCode)
{
	// Release per-socket pending state on any teardown (disconnect, error).
	// Without this, synthesized upload temp files, the pending_requests_ /
	// async_to_transfer_id_ maps and the refresh timer leak, and a late
	// terminal frame could fire into a half-torn-down socket.
	AbortPendingRequests();
	return CControlSocket::DoClose(nErrorCode);
}

void CConnectorControlSocket::AbortPendingRequests()
{
	// Remove any synthesized zero-byte upload temp files whose transfer never
	// reached HandleTransferDone (cancel / disconnect / error before done).
	for (auto const& kv : pending_requests_) {
		auto const& pr = kv.second;
		if (!pr.temp_upload_path.empty()) {
			std::error_code ec;
			std::filesystem::remove(std::filesystem::path(pr.temp_upload_path), ec);
		}
	}
	pending_requests_.clear();
	async_to_transfer_id_.clear();
	pending_refresh_paths_.clear();
	if (refresh_timer_ != 0) {
		stop_timer(refresh_timer_);
		refresh_timer_ = 0;
	}
}

void CConnectorControlSocket::OnPipeMessage(json const& msg)
{
	std::string type = connector_proto::get_msg_type(msg);

	// Responses to our claimed requests — all sockets handle these
	if (type == connector_proto::MSG_LIST_RESULT) {
		HandleListResult(msg);
	}
	else if (type == connector_proto::MSG_RESULT) {
		HandleResult(msg);
	}
	else if (type == connector_proto::MSG_TRANSFER_PROGRESS) {
		HandleTransferProgress(msg);
	}
	else if (type == connector_proto::MSG_TRANSFER_DONE) {
		HandleTransferDone(msg);
	}
	else if (type == connector_proto::MSG_FILE_EXISTS) {
		// file_exists is a response to a claimed transfer request — handled by the socket that owns it
		HandleFileExists(msg);
	}
	// Session-level broadcast messages. open_session used to be gated on
	// is_primary_ so only the browse engine's socket processed it, but
	// that was fragile — if the "primary" ends up being a queue-engine
	// socket for any reason, open_session silently disappears. Process it
	// on every socket instead: HandleOpenSession is idempotent, and the
	// UI callback (via FireSessionOpened) has its own dedup via
	// CState::SetActiveSiteName's early-return-on-no-change.
	else if (type == connector_proto::MSG_OPEN_SESSION) {
		HandleOpenSession(msg);
	}
	// The remaining session events still gate on primary to avoid N-way
	// duplicate logging of welcome / session_state / log text.
	else if (is_primary_) {
		if (type == connector_proto::MSG_WELCOME) {
			log(logmsg::status, L"Connector: handshake complete");
		}
		else if (type == connector_proto::MSG_SESSION_STATE) {
			HandleSessionState(msg);
		}
		else if (type == connector_proto::MSG_LOG) {
			HandleLog(msg);
		}
	}
}

// === Command implementations ===

void CConnectorControlSocket::List(CServerPath const& path, std::wstring const& subDir, int flags)
{
	CServerPath resolved = path;
	if (!subDir.empty()) {
		if (!resolved.AddSegment(subDir)) {
			log(logmsg::error, L"Connector: invalid path");
			Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR));
			return;
		}
	}

	if (resolved.empty()) {
		resolved = currentPath_;
		if (resolved.empty()) {
			resolved.SetType(DEFAULT);
			resolved = CServerPath(L"/");
		}
	}

	auto* pipe = GetPipe();
	if (!pipe) {
		Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED));
		return;
	}

	// Tell the engine we're waiting for an async response
	Push(std::make_unique<CConnectorOpData>(Command::list));

	int id = pipe->NextRequestId();

	json req;
	req["msg"] = connector_proto::MSG_LIST;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["path"] = ToUtf8(resolved.GetPath());

	PendingRequest pr;
	pr.command_type = Command::list;
	pr.path = resolved;
	pr.flags = flags;
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		log(logmsg::error, L"Connector: failed to send list request");
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}

	log(logmsg::status, L"Retrieving directory listing of \"%s\"...", resolved.GetPath());
}

void CConnectorControlSocket::Connect(CServer const& server, Credentials const& credentials)
{
	currentServer_ = server;
	credentials_ = credentials;

	auto* pipe = GetPipe();
	if (!pipe || !pipe->IsConnected()) {
		log(logmsg::error, L"Connector: pipe not connected");
		Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED));
		return;
	}

	pipe->RegisterListener(this);

	log(logmsg::status, L"Connected to The Connector");
	Push(std::make_unique<ResultOpData>(FZ_REPLY_OK));
}

void CConnectorControlSocket::FileTransfer(CFileTransferCommand const& cmd)
{
	auto* pipe = GetPipe();
	if (!pipe) {
		log(logmsg::error, L"Connector: pipe not available for transfer");
		Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED));
		return;
	}

	bool download = cmd.Download();
	std::wstring remote_file = cmd.GetRemoteFile();
	std::wstring remote_full = cmd.GetRemotePath().FormatFilename(remote_file);
	std::wstring local_path;

	if (download) {
		if (cmd.GetWriter()) {
			local_path = cmd.GetWriter().name();
		}
	}
	else {
		if (cmd.GetReader()) {
			local_path = cmd.GetReader().name();
		}
	}

	if (local_path.empty()) {
		log(logmsg::error, L"Connector: transfer has no local path for \"%s\"", remote_file);
		Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR));
		return;
	}

	// "Create new file" in the remote list view is the ONE place stock
	// FZConnector uses a non-file upload source: RemoteListView.cpp builds
	// a CFileTransferCommand with fz::view_reader_factory(L"Empty file",
	// std::string_view()) — an in-memory zero-byte reader whose .name()
	// is the label "Empty file", not a real file path. A grep of the
	// whole tree confirms no other view_reader callers exist (no paste-
	// from-clipboard or copy-to-remote-as-text feature).
	//
	// Stock FZ's SFTP/FTP engines don't care — reader_factory_->open()
	// returns a reader that produces zero bytes, the engine streams
	// zero bytes to the server, and SSH_FXF_CREAT / STOR both produce
	// a real empty remote file.
	//
	// Our C# backend expects a path it can File.Open, so we detect this
	// one case (upload where local_path isn't a real file) and materialize
	// a zero-byte temp file whose path the C# side can stream normally.
	// Both Renci's SftpClient.UploadFile and FluentFTP's UploadStream on
	// an empty stream produce a real empty file on the remote — verified
	// the code paths in both libraries.
	//
	// The temp file is cleaned up in HandleTransferDone.
	std::wstring temp_upload_path;
	if (!download && cmd.GetReader()) {
		auto kind = fz::local_filesys::get_file_type(fz::to_native(local_path));
		if (kind != fz::local_filesys::file) {
			try {
				auto dir = std::filesystem::temp_directory_path();
				auto base = fz::sprintf(L"fzconnector-%u-%u.tmp",
					static_cast<unsigned>(fz::datetime::now().get_time_t() & 0xffffffff),
					static_cast<unsigned>(pipe->NextRequestId()));
				auto tp = dir / std::filesystem::path(base);
				std::ofstream(tp, std::ios::binary | std::ios::trunc).close();
				temp_upload_path = tp.wstring();
				local_path = temp_upload_path;
				log(logmsg::debug_verbose,
					L"Connector: materialized empty upload temp file \"%s\"", temp_upload_path);
			}
			catch (std::exception const& ex) {
				log(logmsg::error,
					L"Connector: failed to create temp upload file: %s",
					fz::to_wstring_from_utf8(ex.what()));
				Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR));
				return;
			}
		}
	}

	// Now we know the request is valid — push the blocking op.
	// Must be CConnectorFileTransferOpData (not CConnectorOpData) so the base
	// class's ResetOperation static_cast to CFileTransferOpData& has a real
	// object to read — otherwise LogTransferResultMessage and UpdateCache
	// read garbage and the FZ_REPLY_OK fails to clear the queue row.
	Push(std::make_unique<CConnectorFileTransferOpData>(cmd));

	int id = pipe->NextRequestId();

	json req;
	req["msg"] = download ? connector_proto::MSG_DOWNLOAD : connector_proto::MSG_UPLOAD;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["remote_path"] = ToUtf8(remote_full);
	req["local_path"] = ToUtf8(local_path);

	PendingRequest pr;
	pr.command_type = Command::transfer;
	pr.temp_upload_path = temp_upload_path;
	// Remember the remote directory so HandleTransferDone can schedule a
	// debounced refresh of the affected pane on successful uploads.
	pr.path = cmd.GetRemotePath();
	pr.is_upload = !download;
	// For uploads, remember the landing filename + size so HandleTransferDone
	// can add the entry to the cached listing in place (size -1 if the local
	// file can't be stat'd — UpdateFile tolerates that and the real size lands
	// on the next natural listing).
	pr.remote_file = remote_file;
	if (!download) {
		pr.upload_size = fz::local_filesys::get_size(fz::to_native(local_path));
	}
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	engine_.transfer_status_.Init(-1, 0, false);
	engine_.transfer_status_.SetStartTime();

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		if (!temp_upload_path.empty()) {
			std::error_code ec;
			std::filesystem::remove(std::filesystem::path(temp_upload_path), ec);
		}
		engine_.transfer_status_.Reset();
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}

	log(logmsg::status, L"%s \"%s\"", download ? L"Downloading" : L"Uploading", remote_file);
}

void CConnectorControlSocket::Delete(CServerPath const& path, std::vector<std::wstring>&& files)
{
	auto* pipe = GetPipe();
	if (!pipe) { Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR)); return; }

	Push(std::make_unique<CConnectorOpData>(Command::del));

	int id = pipe->NextRequestId();

	json file_array = json::array();
	for (auto const& f : files) {
		file_array.push_back(ToUtf8(f));
	}

	json req;
	req["msg"] = connector_proto::MSG_DELETE;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["path"] = ToUtf8(path.GetPath());
	req["files"] = file_array;

	PendingRequest pr;
	pr.command_type = Command::del;
	pr.path = path;
	pr.files = files; // remembered so HandleResult can RemoveFile each from the cache
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		log(logmsg::error, L"Connector: failed to send delete request");
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}
	log(logmsg::status, L"Deleting %zu file(s) from \"%s\"", files.size(), path.GetPath());
}

void CConnectorControlSocket::RemoveDir(CServerPath const& path, std::wstring const& subDir)
{
	auto* pipe = GetPipe();
	if (!pipe) { Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR)); return; }

	Push(std::make_unique<CConnectorOpData>(Command::removedir));

	int id = pipe->NextRequestId();

	json req;
	req["msg"] = connector_proto::MSG_RMDIR;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["path"] = ToUtf8(path.GetPath());
	req["dir"] = ToUtf8(subDir);

	PendingRequest pr;
	pr.command_type = Command::removedir;
	pr.path = path;
	pr.subdir = subDir;
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		log(logmsg::error, L"Connector: failed to send rmdir request");
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}
	log(logmsg::status, L"Removing directory \"%s/%s\"", path.GetPath(), subDir);
}

void CConnectorControlSocket::Mkdir(CServerPath const& path, transfer_flags const&)
{
	auto* pipe = GetPipe();
	if (!pipe) { Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR)); return; }

	Push(std::make_unique<CConnectorOpData>(Command::mkdir));

	int id = pipe->NextRequestId();

	json req;
	req["msg"] = connector_proto::MSG_MKDIR;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["path"] = ToUtf8(path.GetPath());

	PendingRequest pr;
	pr.command_type = Command::mkdir;
	// HandleResult fires SendDirectoryListingNotification(pr.path) on
	// success. For mkdir specifically we want the PARENT pane refreshed
	// (that's where the new directory entry becomes visible) — not the
	// just-created dir itself, which nobody is looking at yet. For all
	// other ops (delete/rmdir/rename/chmod) the command argument is
	// already the parent dir.
	pr.new_dir = path.GetLastSegment(); // leaf to add to the parent listing
	pr.path = path.HasParent() ? path.GetParent() : path;
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		log(logmsg::error, L"Connector: failed to send mkdir request");
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}
	log(logmsg::status, L"Creating directory \"%s\"", path.GetPath());
}

void CConnectorControlSocket::Rename(CRenameCommand const& cmd)
{
	auto* pipe = GetPipe();
	if (!pipe) { Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR)); return; }

	Push(std::make_unique<CConnectorOpData>(Command::rename));

	int id = pipe->NextRequestId();

	json req;
	req["msg"] = connector_proto::MSG_RENAME;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["from_path"] = ToUtf8(cmd.GetFromPath().GetPath());
	req["from_name"] = ToUtf8(cmd.GetFromFile());
	req["to_path"] = ToUtf8(cmd.GetToPath().GetPath());
	req["to_name"] = ToUtf8(cmd.GetToFile());

	PendingRequest pr;
	pr.command_type = Command::rename;
	pr.rename_from_path = cmd.GetFromPath();
	pr.rename_from_name = cmd.GetFromFile();
	pr.rename_to_path = cmd.GetToPath();
	pr.rename_to_name = cmd.GetToFile();
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		log(logmsg::error, L"Connector: failed to send rename request");
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}
	log(logmsg::status, L"Renaming \"%s\" to \"%s\"", cmd.GetFromFile(), cmd.GetToFile());
}

void CConnectorControlSocket::Chmod(CChmodCommand const& cmd)
{
	auto* pipe = GetPipe();
	if (!pipe) { Push(std::make_unique<ResultOpData>(FZ_REPLY_ERROR)); return; }

	Push(std::make_unique<CConnectorOpData>(Command::chmod));

	int id = pipe->NextRequestId();

	json req;
	req["msg"] = connector_proto::MSG_CHMOD;
	req["id"] = id;
	req["session_id"] = session_id_;
	req["path"] = ToUtf8(cmd.GetPath().GetPath());
	req["file"] = ToUtf8(cmd.GetFile());
	req["perms"] = ToUtf8(cmd.GetPermission());

	PendingRequest pr;
	pr.command_type = Command::chmod;
	pr.path = cmd.GetPath();
	pr.chmod_file = cmd.GetFile();
	pr.chmod_perms = cmd.GetPermission();
	pending_requests_[id] = pr;
	pipe->ClaimRequest(id, this);

	if (!pipe->Send(req)) {
		pending_requests_.erase(id);
		log(logmsg::error, L"Connector: failed to send chmod request");
		ResetOperation(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
		return;
	}
}

void CConnectorControlSocket::RawCommand(std::wstring const&)
{
	log(logmsg::error, L"Raw commands not supported in Connector mode");
	Push(std::make_unique<ResultOpData>(FZ_REPLY_NOTSUPPORTED));
}

int CConnectorControlSocket::Disconnect()
{
	// No-op. Stock FZ's queue-engine state machine cycles through
	// disconnect→connect between transfers (originally meant to free a
	// network socket for reuse against a different site). In CONNECTOR
	// mode there's exactly one "site" — the pipe to TheConnector — and
	// the pipe stays open for the FZ process lifetime. Tearing the
	// control socket down here would (a) fire a user-visible
	// "Disconnected from The Connector" log after every transfer, and
	// (b) force a redundant reconnect cycle (re-RegisterListener,
	// re-log "Connected to The Connector") before the next op could
	// run. Short-circuit to FZ_REPLY_OK so the queue proceeds to its
	// next state without any of that churn.
	return FZ_REPLY_OK;
}

void CConnectorControlSocket::Cancel()
{
	// Tell The Connector to stop any in-flight requests for this socket.
	auto* pipe = GetPipe();
	if (pipe && !pending_requests_.empty()) {
		for (auto const& [id, pr] : pending_requests_) {
			json req;
			req["msg"] = connector_proto::MSG_CANCEL;
			req["id"] = id;
			req["session_id"] = session_id_;
			pipe->Send(req);
		}
		log(logmsg::status, L"Cancel requested");
	}

	// Run the base Cancel logic (emits COperationNotification with FZ_REPLY_CANCELED).
	CControlSocket::Cancel();

	// Drop per-socket pending state so late terminal frames for the cancelled
	// requests can't re-enter the Handle* methods, and any synthesized upload
	// temp file / pending refresh timer is released.
	AbortPendingRequests();
}

bool CConnectorControlSocket::SetAsyncRequestReply(CAsyncRequestNotification* pNotification)
{
	if (!pNotification) {
		return false;
	}

	if (pNotification->GetRequestID() == reqId_fileexists) {
		auto* fen = static_cast<CFileExistsNotification*>(pNotification);

		// Map the FZConnector OverwriteAction enum to a protocol string
		char const* action = "skip";
		switch (fen->overwriteAction) {
			case CFileExistsNotification::overwrite:            action = "overwrite"; break;
			case CFileExistsNotification::overwriteNewer:       action = "overwrite_newer"; break;
			case CFileExistsNotification::overwriteSize:        action = "overwrite_size"; break;
			case CFileExistsNotification::overwriteSizeOrNewer: action = "overwrite_size_or_newer"; break;
			case CFileExistsNotification::resume:               action = "resume"; break;
			case CFileExistsNotification::rename:               action = "rename"; break;
			case CFileExistsNotification::skip:                 action = "skip"; break;
			case CFileExistsNotification::ask:
			case CFileExistsNotification::unknown:
			default:                                             action = "skip"; break;
		}

		auto* pipe = GetPipe();
		if (pipe) {
			// The request ID we sent is stored — look up the original transfer id.
			// We use the async request number as a correlation token.
			unsigned int req_num = 0;
			if (auto locked = pNotification->requestNumber_.lock()) {
				req_num = *locked;
			}
			auto it = async_to_transfer_id_.find(req_num);
			int transfer_id = (it != async_to_transfer_id_.end()) ? it->second : 0;
			if (it != async_to_transfer_id_.end()) {
				async_to_transfer_id_.erase(it);
			}

			json reply;
			reply["msg"] = connector_proto::MSG_FILE_EXISTS_REPLY;
			reply["id"] = transfer_id;
			reply["action"] = action;
			if (fen->overwriteAction == CFileExistsNotification::rename && !fen->newName.empty()) {
				reply["new_name"] = ToUtf8(fen->newName);
			}
			pipe->Send(reply);
		}

		// Clear the pending async request on the op stack so SendNextCommand resumes
		if (!operations_.empty()) {
			operations_.back()->pending_async_request_.reset();
		}
	}

	return true;
}

void CConnectorControlSocket::HandleFileExists(json const& msg)
{
	int transfer_id = connector_proto::get_id(msg);

	auto notification = std::make_unique<CFileExistsNotification>();
	notification->download = msg.value("download", true);
	notification->localFile = FromUtf8(msg.value("local_path", ""));
	notification->localSize = msg.value("local_size", int64_t(-1));
	notification->remoteFile = FromUtf8(msg.value("remote_name", ""));
	notification->remoteSize = msg.value("remote_size", int64_t(-1));
	notification->canResume = msg.value("can_resume", true);
	notification->ascii = false;

	std::string local_time = msg.value("local_time", "");
	if (!local_time.empty()) {
		notification->localTime.set(fz::to_wstring_from_utf8(local_time), fz::datetime::utc);
	}
	std::string remote_time = msg.value("remote_time", "");
	if (!remote_time.empty()) {
		notification->remoteTime.set(fz::to_wstring_from_utf8(remote_time), fz::datetime::utc);
	}

	// Track the transfer id so we can reply with the correct correlation
	// once the user answers the dialog.
	// The SendAsyncRequest call below assigns a requestNumber that the UI
	// echoes back in the reply notification.
	log(logmsg::status, L"Target file already exists, waiting for user response");

	// SendAsyncRequest sets the requestNumber on the notification
	auto* raw = notification.get();
	SendAsyncRequest(std::move(notification));

	// Record the mapping from async request number to transfer id
	if (auto locked = raw->requestNumber_.lock()) {
		async_to_transfer_id_[*locked] = transfer_id;
	}
}

// === Response handlers ===

void CConnectorControlSocket::HandleListResult(json const& msg)
{
	int id = connector_proto::get_id(msg);
	auto it = pending_requests_.find(id);
	if (it == pending_requests_.end()) {
		log(logmsg::error, L"Connector: list_result for unknown req_id=%d — dropped", id);
		return;
	}

	auto pr = it->second;
	pending_requests_.erase(it);

	if (!connector_proto::get_success(msg)) {
		log(logmsg::error, L"Directory listing failed: %s", FromUtf8(connector_proto::get_error(msg)));
		ResetOperation(FZ_REPLY_ERROR);
		return;
	}

	std::string path_str = msg.value("path", "");
	CServerPath path(FromUtf8(path_str));
	if (path.empty()) {
		path = pr.path;
	}

	auto entries = msg.value("entries", json::array());
	CDirectoryListing listing = BuildListing(path, entries);

	engine_.GetDirectoryCache().Store(listing, currentServer_);
	currentPath_ = path;

	log(logmsg::reply, L"Directory listing of \"%s\" successful (%zu entries)", path.GetPath(), entries.size());

	SendDirectoryListingNotification(path, false);
	ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::HandleResult(json const& msg)
{
	int id = connector_proto::get_id(msg);
	auto it = pending_requests_.find(id);
	if (it == pending_requests_.end()) return;

	auto pr = it->second;
	pending_requests_.erase(it);

	if (!connector_proto::get_success(msg)) {
		log(logmsg::error, L"Operation failed: %s", FromUtf8(connector_proto::get_error(msg)));
		ResetOperation(FZ_REPLY_ERROR);
		return;
	}

	// Update the directory cache IN PLACE for the affected directory, then fire
	// a (non-primary) listing notification. This is the stock-FileZilla
	// contract: the UI's CacheLookup must HIT a fresh listing for the notify to
	// repaint the pane. The previous code called InvalidateServer (erasing the
	// cache), which left CacheLookup missing → a 'failed' listing → the UI
	// kept showing the stale view until a manual re-list. See CState::SetRemoteDir.
	auto& cache = engine_.GetDirectoryCache();
	switch (pr.command_type) {
	case Command::del:
		for (auto const& f : pr.files) {
			cache.RemoveFile(currentServer_, pr.path, f);
		}
		SendDirectoryListingNotification(pr.path, false);
		break;
	case Command::removedir:
		cache.RemoveDir(currentServer_, pr.path, pr.subdir, CServerPath());
		SendDirectoryListingNotification(pr.path, false);
		break;
	case Command::mkdir:
		cache.UpdateFile(currentServer_, pr.path, pr.new_dir, true, CDirectoryCache::dir);
		SendDirectoryListingNotification(pr.path, false);
		break;
	case Command::rename:
		cache.Rename(currentServer_, pr.rename_from_path, pr.rename_from_name,
			pr.rename_to_path, pr.rename_to_name);
		SendDirectoryListingNotification(pr.rename_from_path, false);
		// A move across directories changes two panes — notify the destination too.
		if (pr.rename_to_path != pr.rename_from_path) {
			SendDirectoryListingNotification(pr.rename_to_path, false);
		}
		break;
	case Command::chmod:
		cache.UpdatePermissions(currentServer_, pr.path, pr.chmod_file, pr.chmod_perms);
		SendDirectoryListingNotification(pr.path, false);
		break;
	default:
		// Unknown mutating op — fall back to the conservative full invalidate.
		if (!pr.path.empty()) {
			cache.InvalidateServer(currentServer_);
			SendDirectoryListingNotification(pr.path, false);
		}
		break;
	}

	ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::HandleTransferProgress(json const& msg)
{
	int id = connector_proto::get_id(msg);
	int64_t bytes = msg.value("bytes", int64_t(0));
	int64_t total_size = msg.value("total_size", int64_t(-1));

	auto it = pending_requests_.find(id);
	if (it == pending_requests_.end()) {
		// Progress for an id we no longer track (cancelled/completed race).
		// Drop silently — don't want to pollute transfer_status_ of the
		// next, unrelated transfer using this socket.
		return;
	}

	// Upgrade the indeterminate "unknown total" status (set in FileTransfer)
	// to a real total the first time TheConnector reports it. Init also
	// resets currentOffset_ to 0 and wipes the start time — both of which
	// match the semantics we want, because no Update() has been applied
	// yet for this transfer and the real transfer clock effectively begins
	// at the first progress frame from TheConnector.
	if (!it->second.total_size_initialized && total_size > 0) {
		engine_.transfer_status_.Init(total_size, 0, false);
		engine_.transfer_status_.SetStartTime();
		it->second.total_size_initialized = true;
		it->second.last_progress_bytes = 0;
	}

	// Convert cumulative → delta. Wire protocol is cumulative (simplest
	// shape for C# callbacks which naturally report cumulative), but
	// fz::Update() wants a delta to add to the running offset.
	int64_t delta = bytes - it->second.last_progress_bytes;
	if (delta < 0) {
		// A backwards progress would corrupt the offset; clamp to 0 and
		// warn once per transfer (resume / restart scenarios can legitimately
		// reset — in that case we drop the outlier frame).
		delta = 0;
	}
	it->second.last_progress_bytes = bytes;

	if (delta > 0) {
		engine_.transfer_status_.Update(delta);
	}
}

void CConnectorControlSocket::HandleTransferDone(json const& msg)
{
	int id = connector_proto::get_id(msg);
	auto it = pending_requests_.find(id);
	if (it == pending_requests_.end()) {
		// Late or duplicate transfer_done — e.g. a frame already in flight when
		// Cancel()/DoClose cleared pending state. The op is already finished;
		// don't Reset an empty op stack or disturb the next transfer's status.
		return;
	}
	std::wstring temp_to_delete = it->second.temp_upload_path;
	CServerPath remote_dir = it->second.path;
	bool was_upload = it->second.is_upload;
	std::wstring remote_file = it->second.remote_file;
	int64_t upload_size = it->second.upload_size;
	pending_requests_.erase(it);

	// Clean up any synthesized zero-byte upload temp file (see FileTransfer).
	if (!temp_to_delete.empty()) {
		std::error_code ec;
		std::filesystem::remove(std::filesystem::path(temp_to_delete), ec);
	}

	engine_.transfer_status_.Reset();

	if (!connector_proto::get_success(msg)) {
		log(logmsg::error, L"Transfer failed: %s", FromUtf8(connector_proto::get_error(msg)));
		ResetOperation(FZ_REPLY_ERROR);
		return;
	}

	// On successful upload, add the new file to the cached listing in place
	// and schedule a debounced refresh of the remote directory so the pane
	// reflects it without the user having to hit refresh. Downloads don't
	// change remote state, so skip them.
	if (was_upload && !remote_dir.empty()) {
		if (!remote_file.empty()) {
			engine_.GetDirectoryCache().UpdateFile(currentServer_, remote_dir,
				remote_file, true, CDirectoryCache::file, upload_size);
		}
		ScheduleRemoteRefresh(remote_dir);
	}

	log(logmsg::status, L"File transfer successful");
	ResetOperation(FZ_REPLY_OK);
}

void CConnectorControlSocket::ScheduleRemoteRefresh(CServerPath const& path)
{
	// Queue the upload's target directory for a debounced re-list. The
	// queue emits a separate CMkdirCommand for each new subfolder, and
	// those mkdir replies handle parent-pane refresh in HandleResult —
	// so we only need to notify the leaf directory where files are
	// actually landing. Walking ancestors here would be invented
	// behavior and produce redundant re-lists.
	pending_refresh_paths_.insert(path);
	if (refresh_timer_ == 0) {
		refresh_timer_ = add_timer(
			fz::duration::from_milliseconds(kRefreshDebounceMs), true);
	}
}

void CConnectorControlSocket::OnRefreshTimer(fz::timer_id id)
{
	if (id == refresh_timer_ && refresh_timer_ != 0) {
		refresh_timer_ = 0;
		FlushPendingRefreshes();
		return;
	}
	// Not our timer — forward to the base class so the engine-layer watchdog
	// (OPTION_TIMEOUT) still fires correctly.
	CControlSocket::OnTimer(id);
}

void CConnectorControlSocket::FlushPendingRefreshes()
{
	if (pending_refresh_paths_.empty()) {
		return;
	}
	auto paths = std::move(pending_refresh_paths_);
	pending_refresh_paths_.clear();
	// No InvalidateServer here — HandleTransferDone already added each uploaded
	// file to the cached listing in place. Erasing the cache would make these
	// notifications no-ops (CacheLookup miss → 'failed' listing → stale view).
	for (auto const& p : paths) {
		SendDirectoryListingNotification(p, false);
	}
}

void CConnectorControlSocket::HandleOpenSession(json const& msg)
{
	std::string new_session_id = msg.value("session_id", "");
	bool session_changed = (!session_id_.empty() && session_id_ != new_session_id);

	session_id_ = new_session_id;
	std::string device = msg.value("device_name", "");
	log(logmsg::status, L"Session opened for device: %s", FromUtf8(device));

	std::string local_dir = msg.value("local_dir", "");
	std::string remote_dir = msg.value("remote_dir", "/");

	if (session_changed) {
		// Different device than before — invalidate all caches.
		// The UI will re-list when it next navigates.
		engine_.GetDirectoryCache().InvalidateServer(currentServer_);
		log(logmsg::status, L"Session switched to new device");
	}

	currentPath_ = CServerPath(FromUtf8(remote_dir));

	if (!local_dir.empty()) {
		log(logmsg::status, L"Local directory: %s", FromUtf8(local_dir));
	}

	auto* pipe = GetPipe();
	if (pipe) {
		json ack;
		ack["msg"] = connector_proto::MSG_SESSION_ACK;
		ack["session_id"] = session_id_;
		pipe->Send(ack);

		// Fire the interface-side callback (registered by FZConnector.cpp)
		// so the UI can update its window title and local dir. Only the
		// primary (browse) socket does this — queue-engine sockets would
		// otherwise fire it once per concurrent transfer and the UI would
		// flicker.
		if (is_primary_) {
			pipe->FireSessionOpened(FromUtf8(device), FromUtf8(local_dir));
		}
	}
}

void CConnectorControlSocket::HandleSessionState(json const& msg)
{
	std::string state = msg.value("state", "");
	if (state == "disconnected") {
		std::string error = msg.value("error", "Connection lost");
		log(logmsg::error, L"Device disconnected: %s", FromUtf8(error));
		DoClose(FZ_REPLY_ERROR | FZ_REPLY_DISCONNECTED);
	}
	else if (state == "connected") {
		log(logmsg::status, L"Device connected");
	}
}

void CConnectorControlSocket::HandleLog(json const& msg)
{
	std::string level_str = msg.value("level", "status");
	std::string text = msg.value("text", "");

	logmsg::type level = logmsg::status;
	if (level_str == "error") level = logmsg::error;
	else if (level_str == "command") level = logmsg::command;
	else if (level_str == "reply") level = logmsg::reply;

	log(level, L"%s", FromUtf8(text));
}

// === Helpers ===

CDirectoryListing CConnectorControlSocket::BuildListing(CServerPath const& path, json const& entries)
{
	CDirectoryListing listing;
	listing.path = path;
	listing.m_firstListTime = fz::monotonic_clock::now();
	listing.m_flags = 0;

	if (!entries.is_array()) {
		log(logmsg::error, L"Connector: list 'entries' is not an array — treating as empty");
		return listing;
	}

	for (auto const& e : entries) {
		if (!e.is_object()) {
			continue; // skip a malformed entry rather than throwing on it
		}
		CDirentry entry;
		entry.name = FromUtf8(e.value("name", ""));
		entry.size = e.value("size", int64_t(-1));
		entry.flags = 0;

		if (e.value("dir", false)) {
			entry.flags |= CDirentry::flag_dir;
			listing.m_flags |= CDirectoryListing::listing_has_dirs;
		}

		std::string mod = e.value("modified", "");
		if (!mod.empty()) {
			entry.time.set(fz::to_wstring_from_utf8(mod), fz::datetime::utc);
		}

		std::string perms = e.value("perms", "");
		if (!perms.empty()) {
			entry.permissions = fz::shared_value<std::wstring>(fz::to_wstring_from_utf8(perms));
			listing.m_flags |= CDirectoryListing::listing_has_perms;
		}

		std::string owner = e.value("owner", "");
		if (!owner.empty()) {
			entry.ownerGroup = fz::shared_value<std::wstring>(fz::to_wstring_from_utf8(owner));
			listing.m_flags |= CDirectoryListing::listing_has_usergroup;
		}

		listing.Append(std::move(entry));
	}

	return listing;
}

std::string CConnectorControlSocket::ToUtf8(std::wstring const& s)
{
	return fz::to_utf8(s);
}

std::wstring CConnectorControlSocket::FromUtf8(std::string const& s)
{
	return fz::to_wstring_from_utf8(s);
}
