#include "../include/engine_options.h"

namespace {

unsigned int register_engine_options()
{
	static int const value = register_options({
		// Disabled (0). Despite the name, OPTION_TIMEOUT is NOT a per-reply
		// watchdog — OnTimer fires only when nothing is pending on the socket
		// AND elapsed > timeout, i.e. it is an idle-inactivity kill timer.
		// In CONNECTOR mode the "connection" is really TheConnector's SSH
		// session reached via a localhost pipe; idle doesn't mean broken,
		// and killing the socket just forces an unnecessary reconnect (new
		// SSH handshake on TheConnector's side) the moment the user clicks
		// anything again. A real reply-watchdog would need to be a separate
		// per-request deadline — filed for later, not this.
		// Detection of a truly dead TheConnector is handled by the pipe
		// reader's EOF path (OnConnectorDisconnect), which is immediate.
		{ "Timeout", 0, option_flags::normal, 0, 9999, [](int& v)
			{
				if (v && v < 10) {
					v = 10;
				}
				return true;
			}
		},
		{ "Logging Debug Level", 0, option_flags::normal, 0, 4 },
		{ "Logging Raw Listing", false, option_flags::normal },
		{ "Reconnect count", 2, option_flags::numeric_clamp, 0, 99 },
		{ "Reconnect delay", 5, option_flags::numeric_clamp, 0, 999 },
		{ "Logging file", L"", option_flags::platform },
		{ "Logging filesize limit", 10, option_flags::normal, 0, 2000 },
		{ "Logging show detailed logs", false, option_flags::internal },
		{ "Size format", 0, option_flags::normal, 0, 4 },
		{ "Size thousands separator", true, option_flags::normal },
		{ "Size decimal places", 1, option_flags::numeric_clamp, 0, 3 },
		{ "Cache TTL", 600, option_flags::numeric_clamp, 30, 60*60*24 }
	});
	return value;
}

option_registrator r(&register_engine_options);
}

optionsIndex mapOption(engineOptions opt)
{
	static unsigned int const offset = register_engine_options();

	auto ret = optionsIndex::invalid;
	if (opt < OPTIONS_ENGINE_NUM) {
		return static_cast<optionsIndex>(opt + offset);
	}
	return ret;
}
