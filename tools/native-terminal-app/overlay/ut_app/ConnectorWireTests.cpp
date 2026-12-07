// Connector SHL1 codec fixtures. Test-only JSON never enters the wire protocol.
#include "precomp.h"
#include "../TerminalConnection/ConnectorWire.h"
#include <fstream>
#include <filesystem>
#include <json/json.h>

using namespace WEX::TestExecution;
using namespace WEX::Common;
using namespace Connector::Shell;

namespace TerminalAppUnitTests
{
    class ConnectorWireTests
    {
        BEGIN_TEST_CLASS(ConnectorWireTests)
        END_TEST_CLASS()

        TEST_METHOD(SharedByteFixtures)
        {
            std::ifstream input("ConnectorFrames.json", std::ios::binary);
            VERIFY_IS_TRUE(input.good());
            Json::Value root;
            input >> root;
            for (const auto& fixture : root["frames"])
            {
                const auto hex = fixture["hex"].asString();
                std::vector<uint8_t> bytes;
                for (size_t i = 0; i < hex.size(); i += 2)
                    bytes.push_back(static_cast<uint8_t>(std::stoul(hex.substr(i, 2), nullptr, 16)));
                const bool valid = fixture["valid"].asBool();
                bool rejected = false;
                try
                {
                    const auto frame = ReadFrame(bytes);
                    VERIFY_IS_TRUE(valid);
                    VERIFY_ARE_EQUAL(fixture["kind"].asUInt(), static_cast<unsigned>(frame.Header.Kind));
                    VERIFY_ARE_EQUAL(fixture["payloadLength"].asUInt(), frame.Header.PayloadLength);
                    VERIFY_ARE_EQUAL(std::stoll(fixture["generation"].asString()), frame.Header.Generation);
                    VERIFY_ARE_EQUAL(std::stoll(fixture["invalidationRevision"].asString()), frame.Header.InvalidationRevision);
                    VERIFY_ARE_EQUAL(std::stoull(fixture["openRequestId"].asString()), frame.Header.OpenRequestId);
                    VERIFY_ARE_EQUAL(std::stoull(fixture["textOffset"].asString()), frame.Header.TextOffset);
                    const auto uuid = [](std::string text) {
                        std::erase(text, '-');
                        Uuid result{};
                        for (size_t i = 0; i < result.size(); ++i)
                            result[i] = static_cast<uint8_t>(std::stoul(text.substr(i * 2, 2), nullptr, 16));
                        return result;
                    };
                    VERIFY_IS_TRUE(uuid(fixture["launchId"].asString()) == frame.Header.LaunchId);
                    VERIFY_IS_TRUE(uuid(fixture["sessionId"].asString()) == frame.Header.SessionId);
                    VERIFY_IS_TRUE(EncodeFrame(frame.Header, frame.Payload) == bytes);
                    // Feed the actual codec one byte at a time, not a second parser.
                    size_t at = 0;
                    const auto streamed = ReadFrame([&](std::span<uint8_t> destination) -> size_t {
                        if (at == bytes.size()) return 0;
                        destination[0] = bytes[at++];
                        return 1;
                    });
                    VERIFY_IS_TRUE(EncodeFrame(streamed.Header, streamed.Payload) == bytes);
                    if (frame.Header.Kind == FrameKind::InputText || frame.Header.Kind == FrameKind::OutputText)
                        VERIFY_IS_TRUE(EncodeText(DecodeText(frame.Payload)) == frame.Payload);
                    if (frame.Header.Kind == FrameKind::Resize)
                    {
                        const auto size = ReadTerminalResize(frame.Payload);
                        VERIFY_ARE_EQUAL(24u, size.Rows);
                        VERIFY_ARE_EQUAL(80u, size.Columns);
                    }
                }
                catch (const std::invalid_argument&) { rejected = true; }
                VERIFY_ARE_EQUAL(!valid, rejected);
                if (!valid && fixture["name"].asString() != "extra-payload")
                {
                    size_t at = 0;
                    bool streamRejected = false;
                    try
                    {
                        (void)ReadFrame([&](std::span<uint8_t> destination) -> size_t {
                            if (at == bytes.size()) return 0;
                            destination[0] = bytes[at++];
                            return 1;
                        });
                    }
                    catch (const std::invalid_argument&) { streamRejected = true; }
                    VERIFY_IS_TRUE(streamRejected);
                }
            }
        }

        TEST_METHOD(TextPreservesNullAndSplitSurrogates)
        {
            const std::u16string text{ u'A', 0, static_cast<char16_t>(0xd83d) };
            const std::vector<uint8_t> expected{ 65, 0, 0, 0, 0x3d, 0xd8 };
            VERIFY_IS_TRUE(EncodeText(text) == expected);
            VERIFY_IS_TRUE(DecodeText(expected) == text);
        }
    };
}
