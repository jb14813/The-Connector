#ifndef FILEZILLA_INTERFACE_CONNECTOR_CALLBACK_GATE_HEADER
#define FILEZILLA_INTERFACE_CONNECTOR_CALLBACK_GATE_HEADER

#include <mutex>
#include <utility>

// Serializes reader-thread post admission against UI-thread teardown.
// The target is borrowed and may only be dereferenced by the UI callback.
template <typename Target>
class ConnectorCallbackGate final
{
public:
	explicit ConnectorCallbackGate(Target* target)
		: target_(target)
	{
	}

	ConnectorCallbackGate(ConnectorCallbackGate const&) = delete;
	ConnectorCallbackGate& operator=(ConnectorCallbackGate const&) = delete;

	template <typename Post>
	bool PostIfOpen(Post&& post)
	{
		std::lock_guard<std::mutex> lock(mutex_);
		if (!target_) {
			return false;
		}

		std::forward<Post>(post)();
		return true;
	}

	Target* TargetIfOpen() const
	{
		std::lock_guard<std::mutex> lock(mutex_);
		return target_;
	}

	void Close()
	{
		std::lock_guard<std::mutex> lock(mutex_);
		target_ = nullptr;
	}

private:
	mutable std::mutex mutex_;
	Target* target_{};
};

#endif
