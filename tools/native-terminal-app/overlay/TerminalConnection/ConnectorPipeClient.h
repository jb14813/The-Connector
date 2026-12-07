#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "ConnectorWire.h"
#include <memory>
#include <mutex>
#include <string>
#include <atomic>

#if defined(CONNECTOR_PIPE_EXPORTS)
#define CONNECTOR_PIPE_API __declspec(dllexport)
#elif defined(CONNECTOR_PIPE_STATIC)
#define CONNECTOR_PIPE_API
#else
#define CONNECTOR_PIPE_API __declspec(dllimport)
#endif

namespace Connector::Shell
{
    struct ConnectorAvailability
    {
        bool Available = false;
        uint32_t ReservedCount = 0;
        int64_t Generation = 0, InvalidationRevision = 0;
    };
    enum class ConnectorSessionState { Opening, Ready, Ended };
    struct ConnectorSessionIdentity
    {
        Uuid SessionId{};
        int64_t Generation = 0, InvalidationRevision = 0;
    };
    struct ConnectorSessionNotice
    {
        ConnectorSessionState State = ConnectorSessionState::Opening;
        uint16_t Reason = 0;
        bool DiscardOutput = false;
        // Only a definitive never-admitted OpenResult, not a reserved SSH error.
        bool AdmissionRefused = false;
    };
    struct ConnectorSessionCallbacks
    {
        std::function<void(const ConnectorSessionNotice&)> StateChanged;
        std::function<void(std::u16string_view)> Output;
    };
    class ConnectorPipeClient;
    // Unstarted capacity belongs to the existing route, not a tab/window.
    // The opaque permit cannot be fabricated or rebound after invalidation.
    class ConnectorOpenReservation final
    {
    public:
        CONNECTOR_PIPE_API ~ConnectorOpenReservation();
    private:
        friend class ConnectorPipeClient;
        ConnectorOpenReservation(std::weak_ptr<ConnectorPipeClient> client) : _client(std::move(client)) {}
        std::weak_ptr<ConnectorPipeClient> _client;
        uint64_t _id = 0;
    };
    class ConnectorPipeSession final
    {
    public:
        CONNECTOR_PIPE_API bool QueueInput(std::u16string_view text);
        CONNECTOR_PIPE_API void Resize(uint32_t columns, uint32_t rows);
        CONNECTOR_PIPE_API void Close() noexcept;
        CONNECTOR_PIPE_API Uuid SessionId() const noexcept;
        CONNECTOR_PIPE_API bool TryGetLiveIdentity(ConnectorSessionIdentity& identity) const noexcept;
        CONNECTOR_PIPE_API ~ConnectorPipeSession();
    private:
        friend class ConnectorPipeClient;
        struct State;
        explicit ConnectorPipeSession(std::shared_ptr<State> state) : _state(std::move(state)) {}
        std::shared_ptr<State> _state;
    };
    // Implemented by strict native trust in the shipped DLL. The fixture links
    // a separate test-only recorded-hash implementation; no runtime switch.
    HANDLE LockAndVerifyParentImage(HANDLE parent);

    class ConnectorPipeClient final : public std::enable_shared_from_this<ConnectorPipeClient>
    {
    public:
        CONNECTOR_PIPE_API static std::shared_ptr<ConnectorPipeClient> Connect(const std::wstring& pipeName, const Uuid& launchId, HANDLE inheritedParent);
        CONNECTOR_PIPE_API ~ConnectorPipeClient();
        ConnectorPipeClient(const ConnectorPipeClient&) = delete;
        ConnectorPipeClient& operator=(const ConnectorPipeClient&) = delete;
        CONNECTOR_PIPE_API Frame Read();
        CONNECTOR_PIPE_API void Write(const FrameHeader& header, std::span<const uint8_t> payload);
        CONNECTOR_PIPE_API void Stop() noexcept;
        // Owning-thread shutdown only; never call from endpoint callbacks.
        CONNECTOR_PIPE_API void WaitForStopped() noexcept;
        CONNECTOR_PIPE_API bool IsStopped() const noexcept;
        // Received unavailable is known; before first Availability/after Stop
        // returns false and clears output. No subscription or I/O is performed.
        CONNECTOR_PIPE_API bool TryGetAvailability(ConnectorAvailability& availability) const noexcept;
        CONNECTOR_PIPE_API bool CanCreateConnection() const noexcept;
        CONNECTOR_PIPE_API std::shared_ptr<ConnectorOpenReservation> ReserveOpen();
        CONNECTOR_PIPE_API void StartRouting(std::function<void(const ConnectorAvailability&)> availability,
            std::function<void()> present, std::function<void(uint32_t)> stopped);
        CONNECTOR_PIPE_API std::shared_ptr<ConnectorPipeSession> RequestOpen(uint32_t columns, uint32_t rows, ConnectorSessionCallbacks callbacks);
        CONNECTOR_PIPE_API std::shared_ptr<ConnectorPipeSession> RequestOpen(
            const std::shared_ptr<ConnectorOpenReservation>& reservation, uint32_t columns, uint32_t rows, ConnectorSessionCallbacks callbacks);
        const Uuid& ContextId() const noexcept { return _context; }
        const Uuid& LaunchId() const noexcept { return _launch; }
    private:
        friend class ConnectorPipeSession;
        friend class ConnectorOpenReservation;
        void ReleaseOpen(uint64_t id) noexcept;
        std::shared_ptr<ConnectorPipeSession> RequestOpenCore(const ConnectorOpenReservation* reservation,
            uint32_t columns, uint32_t rows, ConnectorSessionCallbacks callbacks);
        struct Routing;
        std::shared_ptr<Routing> _routing;
        mutable std::mutex _routingGate;
        std::atomic<bool> _stopped = false;
        void StopRouting() noexcept;
        void JoinRouting() noexcept;
        ConnectorPipeClient(const Uuid& launch, HANDLE parent);
        void Authenticate(const std::wstring& pipeName);
        size_t Transfer(std::span<uint8_t> buffer, bool writing, ULONGLONG deadline);
        Frame ReadFrameUntil(ULONGLONG deadline);
        void WriteFrameUntil(const FrameHeader& header, std::span<const uint8_t> payload, ULONGLONG deadline);
        HANDLE _pipe = INVALID_HANDLE_VALUE;
        HANDLE _parent = nullptr;
        HANDLE _parentImage = INVALID_HANDLE_VALUE;
        HANDLE _stop = nullptr;
        Uuid _launch{}, _context{};
        std::timed_mutex _writer;
        std::mutex _reader;
    };
    // One process binding; implemented only in TerminalConnection.dll.
    CONNECTOR_PIPE_API void BindConnectorClient(const std::shared_ptr<ConnectorPipeClient>& client);
}
