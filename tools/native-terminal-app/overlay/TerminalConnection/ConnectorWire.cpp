#include "ConnectorWire.h"
#include <algorithm>
#include <bit>
#include <stdexcept>

namespace Connector::Shell
{
    namespace
    {
        void Require(bool condition)
        {
            if (!condition) throw std::invalid_argument("Invalid shell frame.");
        }
        uint64_t Get(std::span<const uint8_t> bytes, size_t offset, size_t count)
        {
            uint64_t value = 0;
            for (size_t i = 0; i < count; ++i) value |= static_cast<uint64_t>(bytes[offset + i]) << (8 * i);
            return value;
        }
        void Put(std::span<uint8_t> bytes, size_t offset, uint64_t value, size_t count)
        {
            for (size_t i = 0; i < count; ++i) bytes[offset + i] = static_cast<uint8_t>(value >> (8 * i));
        }
        bool IsZero(const Uuid& id) { return std::all_of(id.begin(), id.end(), [](uint8_t value) { return value == 0; }); }
        bool IsText(FrameKind kind) { return kind == FrameKind::InputText || kind == FrameKind::OutputText; }
        bool IsStream(FrameKind kind) { return IsText(kind) || kind == FrameKind::InputAccepted || kind == FrameKind::OutputConsumed; }
        void ValidateHeader(const FrameHeader& header)
        {
            Require(header.Kind >= FrameKind::ClientHello && header.Kind <= FrameKind::CloseCompanion && !IsZero(header.LaunchId));
            uint32_t length = 0;
            switch (header.Kind)
            {
            case FrameKind::ServerWelcome: length = 16; break;
            case FrameKind::Availability:
            case FrameKind::OpenRequest:
            case FrameKind::SessionEnded:
            case FrameKind::Resize: length = 8; break;
            case FrameKind::OpenResult:
            case FrameKind::CloseCompanion: length = 4; break;
            case FrameKind::InputText:
            case FrameKind::OutputText: length = header.PayloadLength; break;
            default: break;
            }
            Require(length == header.PayloadLength);
            Require(IsText(header.Kind) ? length <= MaximumTextBytes && length % 2 == 0 : length <= 256);
            const bool association = header.Kind >= FrameKind::OpenRequest && header.Kind <= FrameKind::OutputConsumed;
            const bool session = association && header.Kind != FrameKind::OpenRequest && header.Kind != FrameKind::CancelOpen && header.Kind != FrameKind::OpenResult;
            Require(association ? header.OpenRequestId != 0 : header.OpenRequestId == 0 && IsZero(header.SessionId));
            Require(!session || !IsZero(header.SessionId));
            Require((header.Kind != FrameKind::OpenRequest && header.Kind != FrameKind::CancelOpen) || IsZero(header.SessionId));
            Require(association || header.Kind == FrameKind::Availability || (header.Generation == 0 && header.InvalidationRevision == 0));
            Require(IsStream(header.Kind) || header.TextOffset == 0);
        }
        void ValidatePayload(const FrameHeader& header, std::span<const uint8_t> payload)
        {
            Require(payload.size() == header.PayloadLength);
            switch (header.Kind)
            {
            case FrameKind::Availability:
                Require(Get(payload, 0, 4) <= 1 && Get(payload, 4, 4) <= 3);
                break;
            case FrameKind::OpenRequest:
            case FrameKind::Resize:
                (void)ReadTerminalResize(payload);
                break;
            case FrameKind::OpenResult:
                Require(Get(payload, 0, 4) <= 3 && ((Get(payload, 0, 4) == 0) != IsZero(header.SessionId)));
                break;
            case FrameKind::SessionEnded:
                Require(Get(payload, 0, 2) >= 1 && Get(payload, 0, 2) <= 10 && Get(payload, 2, 2) <= 1 && Get(payload, 4, 4) == 0);
                break;
            case FrameKind::CloseCompanion:
                Require(Get(payload, 0, 4) >= 1 && Get(payload, 0, 4) <= 7);
                break;
            default: break;
            }
        }
        void ReadExactly(const std::function<size_t(std::span<uint8_t>)>& read, std::span<uint8_t> bytes)
        {
            while (!bytes.empty())
            {
                const auto count = read(bytes);
                Require(count > 0 && count <= bytes.size());
                bytes = bytes.subspan(count);
            }
        }
    }

    std::array<uint8_t, HeaderSize> EncodeHeader(const FrameHeader& header)
    {
        ValidateHeader(header);
        std::array<uint8_t, HeaderSize> bytes{};
        Put(bytes, 0, 0x314c4853, 4);
        Put(bytes, 4, 1, 2);
        Put(bytes, 6, static_cast<uint16_t>(header.Kind), 2);
        Put(bytes, 8, header.PayloadLength, 4);
        std::copy(header.LaunchId.begin(), header.LaunchId.end(), bytes.begin() + 16);
        std::copy(header.SessionId.begin(), header.SessionId.end(), bytes.begin() + 32);
        Put(bytes, 48, static_cast<uint64_t>(header.Generation), 8);
        Put(bytes, 56, static_cast<uint64_t>(header.InvalidationRevision), 8);
        Put(bytes, 64, header.OpenRequestId, 8);
        Put(bytes, 72, header.TextOffset, 8);
        return bytes;
    }

    FrameHeader ReadHeader(std::span<const uint8_t> bytes)
    {
        Require(bytes.size() == HeaderSize);
        Require(Get(bytes, 0, 4) == 0x314c4853 && Get(bytes, 4, 2) == 1 && Get(bytes, 12, 4) == 0);
        FrameHeader header{};
        header.Kind = static_cast<FrameKind>(Get(bytes, 6, 2));
        header.PayloadLength = static_cast<uint32_t>(Get(bytes, 8, 4));
        std::copy_n(bytes.begin() + 16, 16, header.LaunchId.begin());
        std::copy_n(bytes.begin() + 32, 16, header.SessionId.begin());
        header.Generation = std::bit_cast<int64_t>(Get(bytes, 48, 8));
        header.InvalidationRevision = std::bit_cast<int64_t>(Get(bytes, 56, 8));
        header.OpenRequestId = Get(bytes, 64, 8);
        header.TextOffset = Get(bytes, 72, 8);
        ValidateHeader(header);
        return header;
    }

    std::vector<uint8_t> EncodeFrame(const FrameHeader& header, std::span<const uint8_t> payload)
    {
        const auto bytes = EncodeHeader(header);
        ValidatePayload(header, payload);
        std::vector<uint8_t> frame(bytes.begin(), bytes.end());
        frame.insert(frame.end(), payload.begin(), payload.end());
        return frame;
    }

    Frame ReadFrame(std::span<const uint8_t> bytes)
    {
        Require(bytes.size() >= HeaderSize);
        const auto header = ReadHeader(bytes.first(HeaderSize));
        const auto payload = bytes.subspan(HeaderSize);
        ValidatePayload(header, payload);
        return { header, std::vector<uint8_t>(payload.begin(), payload.end()) };
    }

    Frame ReadFrame(const std::function<size_t(std::span<uint8_t>)>& read)
    {
        std::array<uint8_t, HeaderSize> bytes{};
        ReadExactly(read, bytes);
        const auto header = ReadHeader(bytes);
        std::vector<uint8_t> payload(header.PayloadLength); // bounded header checked first
        ReadExactly(read, payload);
        ValidatePayload(header, payload);
        return { header, std::move(payload) };
    }

    std::vector<uint8_t> EncodeText(std::u16string_view text)
    {
        Require(text.size() <= MaximumTextBytes / 2);
        std::vector<uint8_t> bytes(text.size() * 2);
        for (size_t i = 0; i < text.size(); ++i) Put(bytes, i * 2, text[i], 2);
        return bytes;
    }

    std::u16string DecodeText(std::span<const uint8_t> bytes)
    {
        Require(bytes.size() <= MaximumTextBytes && bytes.size() % 2 == 0);
        std::u16string text(bytes.size() / 2, u'\0');
        for (size_t i = 0; i < text.size(); ++i) text[i] = static_cast<char16_t>(Get(bytes, i * 2, 2));
        return text;
    }

    TerminalResize ReadTerminalResize(std::span<const uint8_t> payload)
    {
        Require(payload.size() == 8);
        const auto columns = static_cast<uint32_t>(Get(payload, 0, 4));
        const auto rows = static_cast<uint32_t>(Get(payload, 4, 4));
        Require(columns >= 1 && columns <= 4096 && rows >= 1 && rows <= 4096);
        return { rows, columns }; // ITerminalConnection.Resize is rows, columns.
    }
}
