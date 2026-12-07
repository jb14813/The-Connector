#ifndef FILEZILLA_ENGINE_CONNECTOR_PIPE_MESSAGE_ACCUMULATOR_HEADER
#define FILEZILLA_ENGINE_CONNECTOR_PIPE_MESSAGE_ACCUMULATOR_HEADER

#include <cstddef>
#include <new>
#include <string>

class ConnectorPipeMessageAccumulator final
{
public:
	explicit ConnectorPipeMessageAccumulator(std::size_t max_size)
		: max_size_(max_size)
	{
	}

	void Append(char const* fragment, std::size_t size)
	{
		if (oversized_) {
			return;
		}

		std::size_t const available = max_size_ - message_.size();
		if (size > available) {
			oversized_ = true;
			std::string{}.swap(message_);
			return;
		}

		try {
			message_.append(fragment, size);
		}
		catch (std::bad_alloc const&) {
			// A peer-controlled frame must not terminate the reader thread when
			// memory is tight. Treat allocation failure like an oversized frame
			// and keep draining to the current message boundary.
			oversized_ = true;
			std::string{}.swap(message_);
		}
	}

	bool IsOversized() const
	{
		return oversized_;
	}

	std::string const& Message() const
	{
		return message_;
	}

private:
	std::size_t max_size_{};
	bool oversized_{};
	std::string message_;
};

#endif
