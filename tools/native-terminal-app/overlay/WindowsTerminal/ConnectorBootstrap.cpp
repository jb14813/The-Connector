#include "ConnectorBootstrap.h"
#include "ConnectorDisplayIdentity.h"
#include "../TerminalConnection/ConnectorPipeClient.h"
#include <shellapi.h>
#include <limits>
#include <string>

namespace Connector::Bootstrap
{
    LaunchAuthority AuthenticateHost()
    {
        int count = 0; auto args = CommandLineToArgvW(GetCommandLineW(), &count);
        if (!args) throw std::invalid_argument("Invalid Connector bootstrap.");
        try
        {
            if (count != 6 || std::wstring_view(args[1]) != L"--connector" ||
                !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32) || !SetDllDirectoryW(L""))
                throw std::invalid_argument("Invalid Connector bootstrap.");
            const auto displayLabel = ParseDisplayToken(args[5]);
            const std::wstring id = args[3];
            if (id.size() != 36) throw std::invalid_argument("Invalid launch ID.");
            Shell::Uuid launch{}; size_t target = 0;
            auto hex = [](wchar_t c) -> uint8_t {
                if (c >= L'0' && c <= L'9') return static_cast<uint8_t>(c-L'0');
                if (c >= L'a' && c <= L'f') return static_cast<uint8_t>(c-L'a'+10);
                if (c >= L'A' && c <= L'F') return static_cast<uint8_t>(c-L'A'+10);
                throw std::invalid_argument("Invalid launch ID.");
            };
            for (size_t i = 0; i < id.size();)
            {
                if (i == 8 || i == 13 || i == 18 || i == 23) { if (id[i++] != L'-') throw std::invalid_argument("Invalid launch ID."); continue; }
                launch[target++] = static_cast<uint8_t>((hex(id[i]) << 4) | hex(id[i+1])); i += 2;
            }
            const std::wstring value = args[4];
            if (value.empty() || value.find_first_not_of(L"0123456789") != std::wstring::npos) throw std::invalid_argument("Invalid parent handle.");
            const auto handle = std::stoull(value);
            if (!handle || handle >= (std::numeric_limits<uintptr_t>::max)()) throw std::invalid_argument("Invalid parent handle.");
            // Sole process-owned authenticated client; no COM activation/factory
            // can manufacture one. The caller retains it across UI lifetime.
            auto client = Shell::ConnectorPipeClient::Connect(args[2], launch, reinterpret_cast<HANDLE>(static_cast<uintptr_t>(handle)));
            LocalFree(args);
            return {std::move(client), displayLabel};
        }
        catch (...) { LocalFree(args); throw; }
    }
}
