#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "../TerminalConnection/ConnectorPipeClient.h"

namespace Connector::Bootstrap
{
    struct LaunchAuthority
    {
        std::shared_ptr<Shell::ConnectorPipeClient> Client;
        std::wstring DisplayLabel;
    };
    // Returns only after the unchanged strict parent/pipe handshake succeeds.
    LaunchAuthority AuthenticateHost();
}
