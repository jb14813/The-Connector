#include "ConnectorPipeClient.h"
#include <algorithm>
#include <chrono>
#include <stdexcept>

namespace Connector::Shell
{
    namespace
    {
        void Require(bool value) { if (!value) throw std::runtime_error("Terminal pipe authentication or I/O failed."); }
        DWORD Remaining(ULONGLONG deadline)
        {
            if (deadline == 0) return INFINITE;
            const auto now = GetTickCount64();
            return now >= deadline ? 0 : static_cast<DWORD>((std::min)(deadline - now, static_cast<ULONGLONG>(MAXDWORD - 1)));
        }
        bool FromConnector(FrameKind kind)
        {
            return kind == FrameKind::Availability || kind == FrameKind::PresentWindow || kind == FrameKind::OpenResult ||
                kind == FrameKind::SessionReady || kind == FrameKind::SessionEnded || kind == FrameKind::InputAccepted ||
                kind == FrameKind::OutputText || kind == FrameKind::CloseCompanion;
        }
    }

    ConnectorPipeClient::ConnectorPipeClient(const Uuid& launch, HANDLE parent) : _parent(parent), _launch(launch)
    {
        _stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        Require(_stop != nullptr);
    }

    std::shared_ptr<ConnectorPipeClient> ConnectorPipeClient::Connect(const std::wstring& pipeName, const Uuid& launchId, HANDLE inheritedParent)
    {
        auto client = std::shared_ptr<ConnectorPipeClient>(new ConnectorPipeClient(launchId, inheritedParent));
        client->Authenticate(pipeName);
        return client;
    }

    void ConnectorPipeClient::Authenticate(const std::wstring& name)
    {
        constexpr std::wstring_view prefix = L"TheConnector.Terminal.";
        Require(name.starts_with(prefix) && name.size() == prefix.size() + 64 &&
            std::all_of(name.begin() + prefix.size(), name.end(), [](wchar_t c) { return (c >= L'0' && c <= L'9') || (c >= L'A' && c <= L'F'); }));
        DWORD flags = 0;
        Require(GetHandleInformation(_parent, &flags) && (flags & HANDLE_FLAG_INHERIT));
        Require(SetHandleInformation(_parent, HANDLE_FLAG_INHERIT, 0));
        Require(WaitForSingleObject(_parent, 0) == WAIT_TIMEOUT);
        _parentImage = LockAndVerifyParentImage(_parent);
        Require(_parentImage != INVALID_HANDLE_VALUE);
        FILETIME creation{}, exit{}, kernel{}, user{};
        Require(GetProcessTimes(_parent, &creation, &exit, &kernel, &user));
        const auto deadline = GetTickCount64() + 10000;
        const auto path = L"\\\\.\\pipe\\" + name;
        while (_pipe == INVALID_HANDLE_VALUE)
        {
            Require(Remaining(deadline) != 0 && WaitForSingleObject(_parent, 0) == WAIT_TIMEOUT);
            _pipe = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
            if (_pipe != INVALID_HANDLE_VALUE) break;
            Require(GetLastError() == ERROR_PIPE_BUSY || GetLastError() == ERROR_FILE_NOT_FOUND);
            WaitNamedPipeW(path.c_str(), (std::min)(Remaining(deadline), DWORD{100}));
        }
        ULONG server = 0;
        Require(GetNamedPipeServerProcessId(_pipe, &server) && server != 0 && server == GetProcessId(_parent));
        FILETIME current{};
        Require(GetProcessTimes(_parent, &current, &exit, &kernel, &user) && CompareFileTime(&creation, &current) == 0 &&
            WaitForSingleObject(_parent, 0) == WAIT_TIMEOUT);
        const auto helloDeadline = GetTickCount64() + 5000;
        WriteFrameUntil({FrameKind::ClientHello, 0, _launch, {}, 0, 0, 0, 0}, {}, helloDeadline);
        const auto welcome = ReadFrameUntil(helloDeadline);
        Require(welcome.Header.Kind == FrameKind::ServerWelcome && welcome.Header.LaunchId == _launch && welcome.Payload.size() == 16);
        std::copy(welcome.Payload.begin(), welcome.Payload.end(), _context.begin());
        Require(std::any_of(_context.begin(), _context.end(), [](uint8_t c) { return c != 0; }));
    }

    size_t ConnectorPipeClient::Transfer(std::span<uint8_t> buffer, bool writing, ULONGLONG deadline)
    {
        if (buffer.empty()) return 0;
        Require((deadline == 0 || Remaining(deadline) != 0) && !IsStopped() && WaitForSingleObject(_parent, 0) == WAIT_TIMEOUT);
        OVERLAPPED op{}; op.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        Require(op.hEvent != nullptr);
        DWORD transferred = 0;
        const auto ok = writing ? WriteFile(_pipe, buffer.data(), static_cast<DWORD>(buffer.size()), &transferred, &op) :
            ReadFile(_pipe, buffer.data(), static_cast<DWORD>(buffer.size()), &transferred, &op);
        DWORD error = ok ? ERROR_SUCCESS : GetLastError();
        if (!ok && error == ERROR_IO_PENDING)
        {
            HANDLE waits[]{op.hEvent, _parent, _stop};
            const auto wait = WaitForMultipleObjects(3, waits, FALSE, Remaining(deadline));
            if (wait != WAIT_OBJECT_0)
            {
                CancelIoEx(_pipe, &op);
                GetOverlappedResult(_pipe, &op, &transferred, TRUE); // drain before stack OVERLAPPED/event disappears
                error = ERROR_OPERATION_ABORTED;
            }
            else error = GetOverlappedResult(_pipe, &op, &transferred, FALSE) ? ERROR_SUCCESS : GetLastError();
        }
        CloseHandle(op.hEvent);
        Require(error == ERROR_SUCCESS && transferred != 0);
        return transferred;
    }

    Frame ConnectorPipeClient::ReadFrameUntil(ULONGLONG deadline)
    {
        return Connector::Shell::ReadFrame([&](std::span<uint8_t> buffer)
        {
            // Read only byte one without a deadline. Once it arrives, assembly
            // gets five seconds, bounded further by the handshake when present.
            if (deadline == 0)
            {
                const auto count = Transfer(buffer.first(1), false, 0);
                deadline = GetTickCount64() + 5000;
                return count;
            }
            return Transfer(buffer, false, deadline);
        });
    }

    void ConnectorPipeClient::WriteFrameUntil(const FrameHeader& header, std::span<const uint8_t> payload, ULONGLONG deadline)
    {
        auto bytes = EncodeFrame(header, payload);
        size_t offset = 0;
        while (offset < bytes.size()) offset += Transfer(std::span{bytes}.subspan(offset), true, deadline);
    }

    Frame ConnectorPipeClient::Read()
    {
        std::unique_lock lock{_reader, std::try_to_lock}; Require(lock.owns_lock());
        try
        {
            auto frame = ReadFrameUntil(0);
            Require(frame.Header.LaunchId == _launch && FromConnector(frame.Header.Kind));
            return frame;
        }
        catch (...) { Stop(); throw; }
    }

    void ConnectorPipeClient::Write(const FrameHeader& header, std::span<const uint8_t> payload)
    {
        Require(header.LaunchId == _launch && (header.Kind == FrameKind::OpenRequest || header.Kind == FrameKind::InputText ||
            header.Kind == FrameKind::Resize || header.Kind == FrameKind::CloseSession || header.Kind == FrameKind::CancelOpen || header.Kind == FrameKind::OutputConsumed));
        const auto deadline = GetTickCount64() + 5000;
        std::unique_lock lock{_writer, std::defer_lock};
        try
        {
            Require(lock.try_lock_for(std::chrono::seconds{5}));
            WriteFrameUntil(header, payload, deadline);
        }
        catch (...) { Stop(); throw; }
    }

    void ConnectorPipeClient::Stop() noexcept
    {
        _stopped = true;
        StopRouting();
        if (_stop) SetEvent(_stop);
        if (_pipe != INVALID_HANDLE_VALUE) CancelIoEx(_pipe, nullptr);
    }
    bool ConnectorPipeClient::IsStopped() const noexcept { return _stopped.load(); }
    void ConnectorPipeClient::WaitForStopped() noexcept
    {
        Stop();
        JoinRouting();
    }
    ConnectorPipeClient::~ConnectorPipeClient()
    {
        Stop();
        JoinRouting();
        if (_pipe != INVALID_HANDLE_VALUE) CloseHandle(_pipe);
        if (_parentImage != INVALID_HANDLE_VALUE) CloseHandle(_parentImage);
        if (_parent) CloseHandle(_parent);
        if (_stop) CloseHandle(_stop);
    }
}
