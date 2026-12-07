#pragma once
#include "ConnectorPipeClient.h"
#include <winrt/Microsoft.Terminal.TerminalConnection.h>

namespace Connector::Shell
{
    enum class ConnectorConnectionIdentityKind : uint32_t { None, Live, Ended };
    struct ConnectorConnectionIdentity
    {
        ConnectorConnectionIdentityKind Kind = ConnectorConnectionIdentityKind::None;
        uint32_t ProcessId = 0;
        Uuid LaunchId{}, ContextId{}, SessionId{};
        int64_t Generation = 0, InvalidationRevision = 0;
    };
    CONNECTOR_PIPE_API winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection CreateConnectorConnection();
    // Sticky local outcome for internal refused-view cleanup, not authority.
    // False for foreign/null connections and every successfully reserved error.
    extern "C" CONNECTOR_PIPE_API bool IsConnectorAdmissionRefused(
        const winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection& connection) noexcept;
    // Point-in-time value only, never a transfer lease or authentication check.
    // False clears every field; callers must revalidate after callbacks/awaits.
    extern "C" CONNECTOR_PIPE_API bool TryGetConnectorConnectionIdentity(
        const winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection& connection,
        ConnectorConnectionIdentity& identity) noexcept;
}
