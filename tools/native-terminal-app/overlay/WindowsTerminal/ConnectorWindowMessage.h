#pragma once
#include <windows.h>
#include <atomic>
#include <stdexcept>

namespace Connector::Bootstrap
{
    // One process-owned notification slot; no payload or UI-object ownership.
    class WindowMessage
    {
        const HWND _window;
        const UINT _message;
        std::atomic<bool> _pending = false;
    public:
        WindowMessage(HWND window, UINT message) : _window(window), _message(message) {}
        void Post()
        {
            if (_pending.exchange(true)) return;
            if (!PostMessageW(_window, _message, 0, 0))
            {
                _pending = false;
                throw std::runtime_error("Connector window notification failed.");
            }
        }
        bool Consume() noexcept { return _pending.exchange(false); }
    };
}
