#include "fzconnector.h"

#include "../include/activity_logger.h"
#include "../include/engine_context.h"
#include "../include/engine_options.h"
#include "../include/logfile_writer.h"
#include "../include/sizeformatting.h"

#include "directorycache.h"
#include "logging_private.h"
#include "pathcache.h"

#include <libfilezilla/event_loop.hpp>
#include <libfilezilla/thread_pool.hpp>

// Rate limiter, TLS trust store, and option_change_handler removed in
// Wave 19 — all were plumbing for the now-stripped FTP/SFTP/HTTP engine
// backends. The Connector protocol owns all networking itself.

class CFZConnectorEngineContext::Impl final
{
public:
	Impl(COptionsBase& options)
		: options_(options)
		, logfile_writer_(options_, loop_)
	    , size_formatter_(options_)
	{
		directory_cache_.SetTtl(fz::duration::from_seconds(options.get_int(OPTION_CACHE_TTL)));
	}

	~Impl()
	{
	}

	COptionsBase& options_;
	fz::thread_pool pool_;
	fz::event_loop loop_{pool_};
	CDirectoryCache directory_cache_;
	CPathCache path_cache_;
	activity_logger activity_logger_;
	logfile_writer logfile_writer_;
	SizeFormatter size_formatter_;
};

CFZConnectorEngineContext::CFZConnectorEngineContext(COptionsBase & options, CustomEncodingConverterBase const& customEncodingConverter)
: options_(options)
, customEncodingConverter_(customEncodingConverter)
, impl_(std::make_unique<Impl>(options))
{
}

CFZConnectorEngineContext::~CFZConnectorEngineContext()
{
}

fz::thread_pool& CFZConnectorEngineContext::GetThreadPool()
{
	return impl_->pool_;
}

fz::event_loop& CFZConnectorEngineContext::GetEventLoop()
{
	return impl_->loop_;
}

CDirectoryCache& CFZConnectorEngineContext::GetDirectoryCache()
{
	return impl_->directory_cache_;
}

CPathCache& CFZConnectorEngineContext::GetPathCache()
{
	return impl_->path_cache_;
}

activity_logger& CFZConnectorEngineContext::GetActivityLogger()
{
	return impl_->activity_logger_;
}

logfile_writer & CFZConnectorEngineContext::GetLogFileWriter()
{
	return impl_->logfile_writer_;
}

SizeFormatter & CFZConnectorEngineContext::size_formatter()
{
	return impl_->size_formatter_;
}
