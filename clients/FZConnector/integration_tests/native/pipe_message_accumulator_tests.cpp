#include "../../src/engine/connector/pipe_message_accumulator.h"
#include "../../src/engine/connector/pipe_message_limits.h"

#include <iostream>
#include <string>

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

	ConnectorPipeMessageAccumulator fragmented(8);
	fragmented.Append("abc", 3);
	fragmented.Append("defgh", 5);
	passed &= Expect(!fragmented.IsOversized(), "exact-limit fragments are accepted");
	passed &= Expect(fragmented.Message() == "abcdefgh", "fragments retain exact order");

	ConnectorPipeMessageAccumulator oversized(8);
	oversized.Append("abcde", 5);
	oversized.Append("fghi", 4);
	passed &= Expect(oversized.IsOversized(), "limit plus one is rejected");
	passed &= Expect(oversized.Message().empty(), "retained bytes are released after overflow");
	oversized.Append("ignored", 7);
	passed &= Expect(oversized.Message().empty(), "later drained fragments are not retained");

	ConnectorPipeMessageAccumulator zeroLimit(0);
	zeroLimit.Append("x", 1);
	passed &= Expect(zeroLimit.IsOversized(), "zero limit rejects nonempty input without underflow");

	passed &= Expect(
		IsConnectorPipeMessageSizeAllowed(kConnectorPipeMaxMessageBytes),
		"sender accepts the exact protocol limit");
	passed &= Expect(
		!IsConnectorPipeMessageSizeAllowed(kConnectorPipeMaxMessageBytes + 1),
		"sender rejects limit plus one before write");

	return passed ? 0 : 1;
}
