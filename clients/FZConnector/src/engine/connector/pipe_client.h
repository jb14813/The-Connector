#ifndef FILEZILLA_ENGINE_CONNECTOR_PIPE_CLIENT_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_PIPE_CLIENT_HEADER

#include <windows.h>
#include <nlohmann/json.hpp>

#include <string>
#include <functional>
#include <thread>
#include <mutex>
#include <condition_variable>
#include <atomic>
#include <vector>
#include <deque>
#include <map>
#include <optional>

using json = nlohmann::json;

// IConnectorPipe — abstract interface so the engine doesn't depend on
// the concrete pipe implementation (which lives in the interface layer).
// Listener interface for sockets to receive pipe messages
class IConnectorPipeListener
{
public:
	virtual ~IConnectorPipeListener() = default;
	virtual void OnConnectorMessage(json const& msg) = 0;
	virtual void OnConnectorDisconnect() = 0;
};

class IConnectorPipe
{
public:
	virtual ~IConnectorPipe() = default;
	virtual bool IsConnected() const = 0;
	virtual bool Send(json const& msg) = 0;
	virtual int NextRequestId() = 0;

	// Register a listener that owns a specific request ID.
	// Messages with matching "id" go to that listener.
	// Messages without "id" (events) go to all listeners.
	virtual void RegisterListener(IConnectorPipeListener* listener) = 0;
	virtual void UnregisterListener(IConnectorPipeListener* listener) = 0;
	virtual void ClaimRequest(int id, IConnectorPipeListener* listener) = 0;

	// Callback fired on engine/reader thread when an open_session message
	// arrives on the primary socket. Interface layer registers this to
	// update the window title and local dir mid-session; it must marshal
	// to the UI thread itself (via wxCallAfter or equivalent) because we
	// invoke from the pipe reader thread.
	using session_opened_cb = std::function<void(std::wstring const& device_name, std::wstring const& local_dir)>;
	virtual void SetSessionOpenedCallback(session_opened_cb cb) = 0;
	virtual void FireSessionOpened(std::wstring const& device_name, std::wstring const& local_dir) = 0;

	// Unsolicited "remote_state_changed" notification. Fired from the pipe
	// reader thread; callback MUST marshal to the UI thread itself.
	using remote_state_changed_cb = std::function<void(std::wstring const& path)>;
	virtual void SetRemoteStateChangedCallback(remote_state_changed_cb cb) = 0;
	virtual void FireRemoteStateChanged(std::wstring const& path) = 0;
};

// Concrete named pipe client implementation.
// Lives in the interface binary, not the engine library.
class ConnectorPipeClient final : public IConnectorPipe
{
public:
	ConnectorPipeClient();
	~ConnectorPipeClient();

	ConnectorPipeClient(ConnectorPipeClient const&) = delete;
	ConnectorPipeClient& operator=(ConnectorPipeClient const&) = delete;

	bool Connect(std::wstring const& pipe_name);
	void Disconnect();
	bool IsConnected() const override { return connected_.load(); }

	bool Send(json const& msg) override;
	int NextRequestId() override { return next_id_++; }

	void RegisterListener(IConnectorPipeListener* listener) override;
	void UnregisterListener(IConnectorPipeListener* listener) override;
	void ClaimRequest(int id, IConnectorPipeListener* listener) override;

	void SetSessionOpenedCallback(session_opened_cb cb) override;
	void FireSessionOpened(std::wstring const& device_name, std::wstring const& local_dir) override;
	void SetRemoteStateChangedCallback(remote_state_changed_cb cb) override;
	void FireRemoteStateChanged(std::wstring const& path) override;

private:
	void ReaderThread();
	void WriterThread();
	void DispatchMessage(json const& msg);
	void NotifyDisconnect();

	HANDLE pipe_{INVALID_HANDLE_VALUE};
	std::atomic<bool> connected_{false};
	std::atomic<bool> shutdown_{false};
	std::thread reader_thread_;
	std::thread writer_thread_;
	std::atomic<int> next_id_{1};

	// Writer queue: Send() enqueues, WriterThread dequeues and writes
	std::mutex write_mutex_;
	std::condition_variable write_event_;
	std::deque<std::string> write_queue_;

	std::mutex listener_mutex_;
	std::vector<IConnectorPipeListener*> listeners_;
	std::map<int, IConnectorPipeListener*> request_owners_;

	// Broadcast-message queue for the bootstrap window.
	//
	// ConnectorPipeClient starts its reader thread immediately on Connect(),
	// before any CConnectorControlSocket has constructed and registered as
	// a listener. Any session-level frame that arrives in that window
	// ([reader starts] -> [first RegisterListener]) has nowhere to go and
	// would be silently dropped. For `welcome` that's harmless (nobody
	// needs it), but for `open_session` it's a real bug — FZ never learns
	// the device name and the window title stays "The Connector".
	//
	// Fix: queue broadcast-eligible frames (id==0 or unclaimed id) when
	// the listener list is empty, then drain them to the newly-registered
	// listener when RegisterListener transitions from empty -> non-empty.
	// Responses that carry a request id are never queued — by construction
	// the socket that issued the request is already registered before its
	// response can arrive, so they never race.
	//
	// Bounded by kMaxBootstrapQueue — any runaway dispatch without a
	// listener past that size drops oldest.
	static constexpr size_t kMaxBootstrapQueue = 128;
	std::deque<json> bootstrap_queue_;

	// Last open_session frame seen. Replayed to every newly registered
	// listener regardless of whether the bootstrap queue is empty.
	//
	// Why this exists separately from bootstrap_queue_: the bootstrap
	// queue only fires for the *first* listener (when listeners_ is empty
	// at dispatch time). The browse-engine socket registers first and
	// drains it. Queue-engine sockets are constructed lazily — when a
	// transfer is queued — so they register after the bootstrap queue
	// has already been consumed and miss the open_session entirely.
	// Their session_id_ stays empty until C# sends another open_session
	// (only on device switch), so every upload/download op frame they
	// emit has session_id="". The C# router treats that as a session
	// mismatch and drops the frame; transfers stall.
	//
	// Caching the most recent open_session and replaying it to every
	// new listener closes the gap. HandleOpenSession is idempotent —
	// it early-exits when the id hasn't changed and only fires the UI
	// callback from the primary socket — so replay can't flicker the
	// title or invalidate caches.
	std::optional<json> last_open_session_;

	std::mutex session_cb_mutex_;
	session_opened_cb session_opened_cb_;
	remote_state_changed_cb remote_state_changed_cb_;
};

#endif
