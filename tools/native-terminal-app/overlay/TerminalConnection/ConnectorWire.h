// Connector SHL1 wire codec: explicit endian fields, canonical UUID bytes.
#pragma once
#include <array>
#include <cstdint>
#include <functional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace Connector::Shell
{
    enum class FrameKind : uint16_t
    {
        ClientHello = 1, ServerWelcome, Availability, PresentWindow, OpenRequest,
        OpenResult, SessionReady, SessionEnded, InputText, InputAccepted,
        Resize, CloseSession, CancelOpen, OutputText, OutputConsumed, CloseCompanion
    };
    using Uuid = std::array<uint8_t, 16>; // RFC byte order, never Windows GUID layout
    struct FrameHeader
    {
        FrameKind Kind;
        uint32_t PayloadLength;
        Uuid LaunchId;
        Uuid SessionId;
        int64_t Generation;
        int64_t InvalidationRevision;
        uint64_t OpenRequestId;
        uint64_t TextOffset;
    };
    struct Frame { FrameHeader Header; std::vector<uint8_t> Payload; };
    struct TerminalResize { uint32_t Rows; uint32_t Columns; };
    constexpr size_t HeaderSize = 80;
    constexpr size_t MaximumTextBytes = 8192;

    std::array<uint8_t, HeaderSize> EncodeHeader(const FrameHeader& header);
    FrameHeader ReadHeader(std::span<const uint8_t> bytes);
    std::vector<uint8_t> EncodeFrame(const FrameHeader& header, std::span<const uint8_t> payload);
    Frame ReadFrame(std::span<const uint8_t> bytes);
    // The overlapped-pipe owner supplies cancellation/deadline-aware reads; this
    // codec assembles fragments without depending on message boundaries.
    Frame ReadFrame(const std::function<size_t(std::span<uint8_t>)>& read);
    std::vector<uint8_t> EncodeText(std::u16string_view text);
    std::u16string DecodeText(std::span<const uint8_t> bytes);
    TerminalResize ReadTerminalResize(std::span<const uint8_t> payload);
}
