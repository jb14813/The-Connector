#include "../../src/interface/connector_callback_gate.h"

#include <functional>
#include <iostream>

namespace {

bool Expect(bool condition, char const* description)
{
	if (!condition) {
		std::cerr << "FAILED: " << description << '\n';
		return false;
	}
	return true;
}

}

int main()
{
	bool passed = true;
	int target{};
	ConnectorCallbackGate<int> gate(&target);
	std::function<void()> queued;
	int posts{};
	int invocations{};

	passed &= Expect(
		gate.PostIfOpen([&] {
			++posts;
			queued = [&] {
				if (gate.TargetIfOpen()) {
					++invocations;
				}
			};
		}),
		"open gate admits a post");
	passed &= Expect(posts == 1, "admitted post runs exactly once");

	gate.Close();

	passed &= Expect(gate.TargetIfOpen() == nullptr, "close invalidates the target");
	passed &= Expect(
		!gate.PostIfOpen([&] { ++posts; }),
		"closed gate rejects later posts");
	passed &= Expect(posts == 1, "rejected post does not run");

	queued();
	passed &= Expect(invocations == 0, "callback queued before close is suppressed after close");

	gate.Close();
	passed &= Expect(gate.TargetIfOpen() == nullptr, "close is idempotent");

	return passed ? 0 : 1;
}
