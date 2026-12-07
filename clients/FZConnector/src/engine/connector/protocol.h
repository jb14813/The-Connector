#ifndef FILEZILLA_ENGINE_CONNECTOR_PROTOCOL_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_PROTOCOL_HEADER

#include <nlohmann/json.hpp>
#include <string>

using json = nlohmann::json;

namespace connector_proto {

// FZConnector → Connector
constexpr const char* MSG_HELLO = "hello";
constexpr const char* MSG_SESSION_ACK = "session_ack";
constexpr const char* MSG_LIST = "list";
constexpr const char* MSG_DOWNLOAD = "download";
constexpr const char* MSG_UPLOAD = "upload";
constexpr const char* MSG_DELETE = "delete";
constexpr const char* MSG_RMDIR = "rmdir";
constexpr const char* MSG_MKDIR = "mkdir";
constexpr const char* MSG_RENAME = "rename";
constexpr const char* MSG_CHMOD = "chmod";
constexpr const char* MSG_FILE_EXISTS_REPLY = "file_exists_reply";
constexpr const char* MSG_CANCEL = "cancel";

// Connector → FZConnector
constexpr const char* MSG_WELCOME = "welcome";
constexpr const char* MSG_OPEN_SESSION = "open_session";
// Legacy receive-only input. Current The Connector closes its owned sidecar
// session/process instead, but accepting this preserves older compatibility.
constexpr const char* MSG_SESSION_STATE = "session_state";
constexpr const char* MSG_LIST_RESULT = "list_result";
constexpr const char* MSG_RESULT = "result";
constexpr const char* MSG_TRANSFER_PROGRESS = "transfer_progress";
constexpr const char* MSG_TRANSFER_DONE = "transfer_done";
constexpr const char* MSG_LOG = "log";
constexpr const char* MSG_FILE_EXISTS = "file_exists";
// Unsolicited — TheConnector mutated the remote filesystem outside of an
// FZ-initiated request (e.g. implicit mkdir during an upload). `path`
// carries the deepest directory whose contents changed; FZ walks
// ancestors and re-lists any that match the current pane.
constexpr const char* MSG_REMOTE_STATE_CHANGED = "remote_state_changed";

inline std::string get_msg_type(json const& msg) {
	return msg.value("msg", "");
}

inline int get_id(json const& msg) {
	return msg.value("id", 0);
}

inline std::string get_session_id(json const& msg) {
	return msg.value("session_id", "");
}

inline bool get_success(json const& msg) {
	return msg.value("success", false);
}

inline std::string get_error(json const& msg) {
	return msg.value("error", "");
}

} // namespace connector_proto

#endif
