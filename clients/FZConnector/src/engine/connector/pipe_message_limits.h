#ifndef FILEZILLA_ENGINE_CONNECTOR_PIPE_MESSAGE_LIMITS_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_PIPE_MESSAGE_LIMITS_HEADER

#include <cstddef>

inline constexpr std::size_t kConnectorPipeMaxMessageBytes = 64 * 1024 * 1024;

inline constexpr bool IsConnectorPipeMessageSizeAllowed(std::size_t size)
{
	return size <= kConnectorPipeMaxMessageBytes;
}

#endif
