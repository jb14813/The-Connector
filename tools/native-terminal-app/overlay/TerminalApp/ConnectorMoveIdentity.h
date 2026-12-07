// Copyright (c) The Connector contributors.
// Licensed under the MIT license.
#pragma once
#include "../TerminalConnection/ConnectorConnection.h"

namespace Connector::Presentation
{
    // Wire UUIDs use RFC byte order, not the Windows GUID memory layout.
    inline winrt::guid MoveGuid(const Shell::Uuid& bytes) noexcept
    {
        winrt::guid value{};
        value.Data1 = (uint32_t(bytes[0]) << 24) | (uint32_t(bytes[1]) << 16) | (uint32_t(bytes[2]) << 8) | bytes[3];
        value.Data2 = uint16_t((uint16_t(bytes[4]) << 8) | bytes[5]);
        value.Data3 = uint16_t((uint16_t(bytes[6]) << 8) | bytes[7]);
        std::copy_n(bytes.begin() + 8, 8, value.Data4);
        return value;
    }

    inline winrt::TerminalApp::ConnectorMoveIdentity MoveIdentity(const Shell::ConnectorConnectionIdentity& value, uint64_t contentId) noexcept
    {
        return { value.ProcessId, MoveGuid(value.LaunchId), MoveGuid(value.ContextId), contentId,
                 static_cast<uint32_t>(value.Kind), MoveGuid(value.SessionId), value.Generation, value.InvalidationRevision };
    }

    inline bool SameMoveIdentity(const winrt::TerminalApp::ConnectorMoveIdentity& left,
                                 const winrt::TerminalApp::ConnectorMoveIdentity& right) noexcept
    {
        return left.ProcessId == right.ProcessId && left.LaunchId == right.LaunchId && left.ContextId == right.ContextId &&
            left.ContentId == right.ContentId && left.Kind == right.Kind && left.SessionId == right.SessionId &&
            left.Generation == right.Generation && left.Revision == right.Revision;
    }
}
