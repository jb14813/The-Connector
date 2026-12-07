#include "pipe_client.h"
#include "pipe_message_accumulator.h"
#include "pipe_message_limits.h"
#include "protocol.h"

#include <libfilezilla/string.hpp>

#include <algorithm>

namespace {

constexpr DWORD kPipeReadChunkBytes = 1024 * 1024;

}

ConnectorPipeClient::ConnectorPipeClient() = default;

ConnectorPipeClient::~ConnectorPipeClient()
{
	Disconnect();
}

bool ConnectorPipeClient::Connect(std::wstring const& pipe_name)
{
	if (connected_) {
		return true;
	}

	pipe_ = CreateFileW(
		pipe_name.c_str(),
		GENERIC_READ | GENERIC_WRITE,
		0, nullptr,
		OPEN_EXISTING,
		FILE_FLAG_OVERLAPPED,
		nullptr
	);

	if (pipe_ == INVALID_HANDLE_VALUE) {
		return false;
	}

	DWORD mode = PIPE_READMODE_MESSAGE;
	if (!SetNamedPipeHandleState(pipe_, &mode, nullptr, nullptr)) {
		CloseHandle(pipe_);
		pipe_ = INVALID_HANDLE_VALUE;
		return false;
	}

	shutdown_ = false;
	connected_ = true;

	// Start the reader and writer threads
	reader_thread_ = std::thread(&ConnectorPipeClient::ReaderThread, this);
	writer_thread_ = std::thread(&ConnectorPipeClient::WriterThread, this);

	// Send hello (goes through the write queue)
	json hello;
	hello["msg"] = "hello";
	hello["version"] = 1;
	if (!Send(hello)) {
		Disconnect();
		return false;
	}

	return true;
}

void ConnectorPipeClient::Disconnect()
{
	shutdown_ = true;
	connected_ = false;

	// Wake the writer thread
	write_event_.notify_one();

	if (pipe_ != INVALID_HANDLE_VALUE) {
		CancelIoEx(pipe_, nullptr);
		CloseHandle(pipe_);
		pipe_ = INVALID_HANDLE_VALUE;
	}

	if (reader_thread_.joinable()) {
		reader_thread_.join();
	}
	if (writer_thread_.joinable()) {
		writer_thread_.join();
	}
}

// Send enqueues the message for the writer thread — never blocks the caller.
bool ConnectorPipeClient::Send(json const& msg)
{
	if (!connected_) {
		return false;
	}

	std::string data = msg.dump();
	if (!IsConnectorPipeMessageSizeAllowed(data.size())) {
		return false;
	}
	{
		std::lock_guard<std::mutex> lock(write_mutex_);
		write_queue_.push_back(std::move(data));
	}
	write_event_.notify_one();
	return true;
}

void ConnectorPipeClient::RegisterListener(IConnectorPipeListener* listener)
{
	std::deque<json> drain;
	std::optional<json> open_session_replay;
	{
		std::lock_guard<std::mutex> lock(listener_mutex_);
		// Dedup — CConnectorControlSocket::Connect() is idempotent (the
		// queue engine may call it repeatedly across state transitions)
		// but RegisterListener used to push_back unconditionally, so a
		// second Connect() re-registered the same pointer and every
		// broadcast frame dispatched twice. Skip if already present.
		if (std::find(listeners_.begin(), listeners_.end(), listener) != listeners_.end()) {
			return;
		}
		bool const was_empty = listeners_.empty();
		listeners_.push_back(listener);

		// First listener to register in this (possibly post-empty) window
		// inherits any broadcast frames we had to queue while nobody was
		// listening. Move the queue out under lock and drain it below
		// without holding listener_mutex_, so the listener's reentrant
		// calls back into the pipe client (Send, ClaimRequest, etc.)
		// can take the lock themselves.
		if (was_empty && !bootstrap_queue_.empty()) {
			drain = std::move(bootstrap_queue_);
			bootstrap_queue_.clear();
		}

		// Replay the most recent open_session to every new listener,
		// even if the bootstrap queue is empty. Queue-engine sockets
		// register after the browse engine has already drained the
		// bootstrap queue, so without this they never learn the current
		// session_id and emit op frames with session_id="". See
		// last_open_session_ in pipe_client.h for the full rationale.
		//
		// Skip if the replay frame is already in `drain` (first listener
		// case — the original open_session is in the bootstrap queue and
		// will be delivered there). Otherwise replay it explicitly.
		if (last_open_session_ && drain.empty()) {
			open_session_replay = *last_open_session_;
		}
	}

	for (auto& msg : drain) {
		listener->OnConnectorMessage(msg);
	}
	if (open_session_replay) {
		listener->OnConnectorMessage(*open_session_replay);
	}
}

void ConnectorPipeClient::UnregisterListener(IConnectorPipeListener* listener)
{
	std::lock_guard<std::mutex> lock(listener_mutex_);
	listeners_.erase(
		std::remove(listeners_.begin(), listeners_.end(), listener),
		listeners_.end());

	for (auto it = request_owners_.begin(); it != request_owners_.end(); ) {
		if (it->second == listener) {
			it = request_owners_.erase(it);
		} else {
			++it;
		}
	}
}

void ConnectorPipeClient::ClaimRequest(int id, IConnectorPipeListener* listener)
{
	std::lock_guard<std::mutex> lock(listener_mutex_);
	request_owners_[id] = listener;
}

// Writer thread: drains write_queue_ and writes to the pipe.
// This is the ONLY thread that calls WriteFile.
void ConnectorPipeClient::WriterThread()
{
	while (!shutdown_) {
		std::string data;
		{
			std::unique_lock<std::mutex> lock(write_mutex_);
			write_event_.wait(lock, [this] {
				return !write_queue_.empty() || shutdown_;
			});
			if (shutdown_) break;
			if (write_queue_.empty()) continue;
			data = std::move(write_queue_.front());
			write_queue_.pop_front();
		}

		// Synchronous write on this dedicated thread using overlapped struct
		OVERLAPPED ov{};
		ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

		DWORD written = 0;
		BOOL ok = WriteFile(pipe_, data.c_str(), static_cast<DWORD>(data.size()), &written, &ov);
		if (!ok && GetLastError() == ERROR_IO_PENDING) {
			// Wait for the write to complete
			ok = GetOverlappedResult(pipe_, &ov, &written, TRUE);
		}
		CloseHandle(ov.hEvent);

		if (!ok || written != static_cast<DWORD>(data.size())) {
			if (!shutdown_) {
				connected_ = false;
				NotifyDisconnect();
			}
			break;
		}
	}
}

// Reader thread: reads messages from the pipe, dispatches to listeners.
void ConnectorPipeClient::ReaderThread()
{
	std::vector<char> buffer(kPipeReadChunkBytes);

	while (!shutdown_) {
		ConnectorPipeMessageAccumulator message(kConnectorPipeMaxMessageBytes);
		bool disconnected = false;

		for (;;) {
			OVERLAPPED ov{};
			ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
			if (!ov.hEvent) {
				disconnected = true;
				break;
			}

			DWORD bytes_read = 0;
			BOOL ok = ReadFile(
				pipe_, buffer.data(), static_cast<DWORD>(buffer.size()),
				&bytes_read, &ov);
			DWORD error = ok ? ERROR_SUCCESS : GetLastError();
			if (!ok && error == ERROR_IO_PENDING) {
				ok = GetOverlappedResult(pipe_, &ov, &bytes_read, TRUE);
				error = ok ? ERROR_SUCCESS : GetLastError();
			}
			CloseHandle(ov.hEvent);

			bool const has_more = !ok && error == ERROR_MORE_DATA;
			if ((!ok && !has_more) || bytes_read == 0) {
				disconnected = true;
				break;
			}

			// Once the cap is exceeded, the accumulator stops retaining bytes;
			// this loop still drains every ERROR_MORE_DATA fragment so the next
			// iteration starts at a fresh message-mode boundary.
			message.Append(buffer.data(), bytes_read);

			if (!has_more) {
				break;
			}
		}

		if (disconnected) {
			if (!shutdown_) {
				connected_ = false;
				NotifyDisconnect();
			}
			break;
		}

		if (message.IsOversized()) {
			continue;
		}

		try {
			json msg = json::parse(message.Message());
			DispatchMessage(msg);
		}
		catch (json::exception const&) {
			// Malformed or wrong-typed message — skip. Must catch the whole
			// nlohmann hierarchy (type_error as well as parse_error): an
			// unexpected field type must not throw out of the reader thread
			// and terminate the process.
		}
	}
}

void ConnectorPipeClient::NotifyDisconnect()
{
	std::lock_guard<std::mutex> lock(listener_mutex_);
	for (auto* listener : listeners_) {
		listener->OnConnectorDisconnect();
	}
}

void ConnectorPipeClient::DispatchMessage(json const& msg)
{
	// remote_state_changed is unsolicited and has no id — route it directly
	// to the UI callback before taking the listener lock. The control sockets
	// in the engine layer have no use for it (they'd just drop it), and
	// invalidation/refresh happens at the UI layer where CState lives.
	std::string const type = connector_proto::get_msg_type(msg);
	if (type == connector_proto::MSG_REMOTE_STATE_CHANGED) {
		std::string path_utf8 = msg.value("path", "");
		FireRemoteStateChanged(fz::to_wstring_from_utf8(path_utf8));
		return;
	}

	std::lock_guard<std::mutex> lock(listener_mutex_);

	// Cache the latest open_session for replay to listeners that register
	// after this dispatch. Queue-engine sockets are created lazily and
	// would otherwise miss the session_id binding — see last_open_session_
	// in pipe_client.h.
	if (type == connector_proto::MSG_OPEN_SESSION) {
		last_open_session_ = msg;
	}

	int id = connector_proto::get_id(msg);

	if (id != 0) {
		auto it = request_owners_.find(id);
		if (it != request_owners_.end()) {
			it->second->OnConnectorMessage(msg);

			std::string type = connector_proto::get_msg_type(msg);
			if (type == connector_proto::MSG_LIST_RESULT ||
				type == connector_proto::MSG_RESULT ||
				type == connector_proto::MSG_TRANSFER_DONE) {
				request_owners_.erase(it);
			}
			return;
		}
		// id != 0 but unclaimed: fall through to broadcast/queue.
		// This happens when the response arrives before the owning
		// socket has registered, which is exactly the bootstrap race.
	}

	if (listeners_.empty()) {
		// Bootstrap race: the reader thread got a frame before any
		// CConnectorControlSocket registered itself. Queue the frame
		// for replay from RegisterListener when a listener arrives.
		// See bootstrap_queue_ in pipe_client.h for rationale.
		if (bootstrap_queue_.size() >= kMaxBootstrapQueue) {
			bootstrap_queue_.pop_front();
		}
		bootstrap_queue_.push_back(msg);
		return;
	}

	for (auto* listener : listeners_) {
		listener->OnConnectorMessage(msg);
	}
}

void ConnectorPipeClient::SetSessionOpenedCallback(session_opened_cb cb)
{
	std::lock_guard<std::mutex> lock(session_cb_mutex_);
	session_opened_cb_ = std::move(cb);
}

void ConnectorPipeClient::FireSessionOpened(std::wstring const& device_name, std::wstring const& local_dir)
{
	session_opened_cb cb;
	{
		std::lock_guard<std::mutex> lock(session_cb_mutex_);
		cb = session_opened_cb_;
	}
	if (cb) {
		try { cb(device_name, local_dir); }
		catch (...) { /* swallow — we're on reader thread, don't crash */ }
	}
}

void ConnectorPipeClient::SetRemoteStateChangedCallback(remote_state_changed_cb cb)
{
	std::lock_guard<std::mutex> lock(session_cb_mutex_);
	remote_state_changed_cb_ = std::move(cb);
}

void ConnectorPipeClient::FireRemoteStateChanged(std::wstring const& path)
{
	remote_state_changed_cb cb;
	{
		std::lock_guard<std::mutex> lock(session_cb_mutex_);
		cb = remote_state_changed_cb_;
	}
	if (cb) {
		try { cb(path); }
		catch (...) { /* swallow — we're on reader thread, don't crash */ }
	}
}
