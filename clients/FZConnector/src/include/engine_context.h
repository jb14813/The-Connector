#ifndef FILEZILLA_ENGINE_CONTEXT_HEADER
#define FILEZILLA_ENGINE_CONTEXT_HEADER

#include "visibility.h"

#include <memory>

class activity_logger;
class CDirectoryCache;
class COptionsBase;
class CPathCache;
class logfile_writer;
class SizeFormatter;

namespace fz {
class event_loop;
class thread_pool;
}

class FZC_PUBLIC_SYMBOL CustomEncodingConverterBase
{
public:
	virtual ~CustomEncodingConverterBase() = default;

	virtual std::wstring toLocal(std::wstring const& encoding, char const* buffer, size_t len) const = 0;
	virtual std::string toServer(std::wstring const& encoding, wchar_t const* buffer, size_t len) const = 0;
};

// There can be multiple engines, but there can be at most one context
class FZC_PUBLIC_SYMBOL CFZConnectorEngineContext final
{
public:
	CFZConnectorEngineContext(COptionsBase & options, CustomEncodingConverterBase const& customEncodingConverter);
	~CFZConnectorEngineContext();

	COptionsBase& GetOptions() { return options_; }
	fz::thread_pool& GetThreadPool();
	fz::event_loop& GetEventLoop();
	CDirectoryCache& GetDirectoryCache();
	CPathCache& GetPathCache();
	CustomEncodingConverterBase const& GetCustomEncodingConverter() { return customEncodingConverter_; }
	activity_logger& GetActivityLogger();
	logfile_writer & GetLogFileWriter();
	SizeFormatter & size_formatter();

	// Connector IPC pipe — shared across all engines.
	// Set by the interface layer. Not owned by the context.
	class IConnectorPipe* connector_pipe_{};

protected:
	COptionsBase& options_;
	CustomEncodingConverterBase const& customEncodingConverter_;

	class Impl;
	std::unique_ptr<Impl> impl_;
};

#endif
