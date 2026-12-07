#include "ConnectorPipeClient.h"
#include <algorithm>
#include <atomic>
#include <thread>
#include <stdexcept>
#include <condition_variable>
#include <deque>
#include <optional>
#include <unordered_set>

namespace Connector::Shell
{
    namespace
    {
        void Check(bool condition) { if (!condition) throw std::runtime_error("Invalid Connector session association."); }
        uint32_t Word(const std::vector<uint8_t>& bytes, size_t offset = 0)
        {
            return static_cast<uint32_t>(bytes[offset]) | (static_cast<uint32_t>(bytes[offset+1]) << 8) |
                (static_cast<uint32_t>(bytes[offset+2]) << 16) | (static_cast<uint32_t>(bytes[offset+3]) << 24);
        }
        std::array<uint8_t, 8> SizePayload(uint32_t columns, uint32_t rows)
        {
            Check(columns >= 1 && columns <= 4096 && rows >= 1 && rows <= 4096);
            std::array<uint8_t, 8> result{};
            for (size_t i = 0; i < 4; ++i) { result[i] = static_cast<uint8_t>(columns >> (8*i)); result[i+4] = static_cast<uint8_t>(rows >> (8*i)); }
            return result;
        }
    }

    struct ConnectorPipeSession::State
    {
        std::weak_ptr<ConnectorPipeClient> Client;
        FrameHeader Identity{};
        ConnectorSessionCallbacks Callbacks;
        bool Reserved = false, Ready = false, Closed = false, Issued = false, OpenPending = true;
        bool ClosePending = false, RemoteEnded = false, WorkerFinished = false, ResizePending = false;
        uint32_t Columns = 80, Rows = 24;
        uint64_t InputSent = 0, InputAccepted = 0, OutputReceived = 0, OutputConsumed = 0, AckSent = 0;
        size_t InputFrameUnits = 0, OutputUnits = 0, OutputFrames = 0, ActiveCallbacks = 0;
        ULONGLONG Created = GetTickCount64(), InputProgress = Created, OutputProgress = Created;
        std::u16string Input;
        std::deque<Frame> Output;
        std::optional<ConnectorSessionNotice> Notice;
        std::thread Worker;
        ~State()
        {
            if (Worker.joinable())
            {
                if (Worker.get_id() == std::this_thread::get_id()) Worker.detach();
                else Worker.join();
            }
        }
    };

    struct ConnectorPipeClient::Routing
    {
        std::mutex Gate;
        std::condition_variable Changed;
        std::atomic<bool> Stopping = false;
        ConnectorAvailability Availability;
        bool ReceivedAvailability = false;
        bool CapacityDirty = false;
        uint64_t LastReservation = 0;
        std::unordered_set<uint64_t> Reservations;
        uint64_t LastRequest = 0;
        int64_t HighestGeneration = 0;
        std::vector<std::shared_ptr<ConnectorPipeSession::State>> Sessions;
        std::function<void(const ConnectorAvailability&)> OnAvailability;
        std::function<void()> OnPresent;
        std::function<void(uint32_t)> OnStopped;
        std::thread Reader, Writer;
        size_t Rotation = 0;
        bool HasCapacity() const noexcept
        {
            return !Stopping && ReceivedAvailability && Availability.Available &&
                (std::max)(static_cast<size_t>(Availability.ReservedCount), Sessions.size()) + Reservations.size() < 3;
        }
        void CapacityChanged() noexcept { CapacityDirty = true; Changed.notify_all(); }
        static void End(const std::shared_ptr<ConnectorPipeSession::State>& session, uint16_t reason)
        {
            if (session->Closed) return;
            session->Closed = true; session->Ready = false; session->ClosePending = true;
            session->Input.clear(); session->ResizePending = false;
            for (const auto& frame : session->Output) { session->OutputUnits -= frame.Payload.size()/2; --session->OutputFrames; }
            session->Output.clear();
            session->Notice = ConnectorSessionNotice{ConnectorSessionState::Ended, reason, true};
        }
        void Consume(const std::shared_ptr<ConnectorPipeSession::State>& session)
        {
            std::unique_lock lock{Gate};
            for (;;)
            {
                Changed.wait(lock, [&] { return Stopping || session->Notice || !session->Output.empty() || session->RemoteEnded; });
                if (Stopping) break;
                if (session->Notice)
                {
                    const auto notice = *session->Notice; session->Notice.reset();
                    const auto notify = session->Callbacks.StateChanged;
                    ++session->ActiveCallbacks;
                    lock.unlock();
                    bool failed = false;
                    try { if (notify) notify(notice); } catch (...) { failed = true; }
                    lock.lock();
                    --session->ActiveCallbacks;
                    if (failed) End(session, 9);
                    Changed.notify_all();
                    continue;
                }
                if (!session->Output.empty())
                {
                    auto frame = std::move(session->Output.front()); session->Output.pop_front();
                    const auto output = session->Callbacks.Output;
                    ++session->ActiveCallbacks;
                    lock.unlock();
                    bool failed = !output;
                    try { if (output) output(DecodeText(frame.Payload)); } catch (...) { failed = true; }
                    lock.lock();
                    --session->ActiveCallbacks;
                    session->OutputUnits -= frame.Payload.size()/2; --session->OutputFrames;
                    if (failed) End(session, 9);
                    else if (!session->Closed && !Stopping)
                    {
                        session->OutputConsumed = frame.Header.TextOffset;
                        session->OutputProgress = GetTickCount64();
                    }
                    Changed.notify_all();
                    continue;
                }
                if (session->RemoteEnded) break;
            }
            session->WorkerFinished = true;
            Changed.notify_all();
        }
        void Send(ConnectorPipeClient& client)
        {
            try
            {
                std::unique_lock lock{Gate};
                while (!Stopping)
                {
                    if (std::erase_if(Sessions, [](const auto& s) { return s->RemoteEnded && s->WorkerFinished; }))
                        CapacityChanged();
                    if (CapacityDirty)
                    {
                        CapacityDirty = false;
                        const auto snapshot = Availability;
                        lock.unlock();
                        if (OnAvailability) OnAvailability(snapshot);
                        lock.lock();
                        // The callback can reserve/release. Recheck rather than
                        // losing its dirty flag or writing after owned Stop.
                        continue;
                    }
                    const auto now = GetTickCount64();
                    for (const auto& session : Sessions)
                    {
                        if (!session->Ready && !session->Closed && now-session->Created >= 15000) End(session, 10);
                        if ((session->InputFrameUnits && now-session->InputProgress >= 30000) ||
                            (session->OutputFrames && now-session->OutputProgress >= 30000)) End(session, 10);
                    }
                    std::optional<Frame> pending;
                    const auto count = Sessions.size();
                    // One coalesced slot per control kind/session; at most12
                    // controls, each <=8 bytes, below the64x256 endpoint limit.
                    for (size_t pass = 0; pass < 2 && !pending; ++pass)
                    for (size_t n = 0; n < count && !pending; ++n)
                    {
                        const auto index = (Rotation+n)%count;
                        const auto& session = Sessions[index];
                        auto header = session->Identity;
                        std::vector<uint8_t> payload;
                        bool selected = false;
                        if (pass == 0)
                        {
                            if (session->Closed && session->OpenPending)
                            {
                                session->OpenPending = false; session->ClosePending = false; session->RemoteEnded = true;
                                Changed.notify_all();
                            }
                            else if (session->OpenPending)
                            {
                                const auto size = SizePayload(session->Columns, session->Rows);
                                payload.assign(size.begin(), size.end()); header.Kind = FrameKind::OpenRequest;
                                session->OpenPending = false; session->Issued = true; selected = true;
                            }
                            else if (session->ClosePending)
                            {
                                header.Kind = session->Reserved ? FrameKind::CloseSession : FrameKind::CancelOpen;
                                if (!session->Reserved) header.SessionId = {};
                                session->ClosePending = false; selected = true;
                            }
                            else if (!session->Closed && session->OutputConsumed != session->AckSent)
                            {
                                header.Kind = FrameKind::OutputConsumed; header.TextOffset = session->OutputConsumed;
                                session->AckSent = session->OutputConsumed; selected = true;
                            }
                            else if (!session->Closed && session->Reserved && session->ResizePending)
                            {
                                const auto size = SizePayload(session->Columns, session->Rows);
                                payload.assign(size.begin(), size.end()); header.Kind = FrameKind::Resize;
                                session->ResizePending = false; selected = true;
                            }
                        }
                        else if (session->Ready && !session->Closed && !session->InputFrameUnits && !session->Input.empty())
                        {
                            const auto units = (std::min)(size_t{4096}, session->Input.size());
                            Check(session->InputSent <= UINT64_MAX-units);
                            payload = EncodeText(std::u16string_view(session->Input).substr(0, units));
                            header.Kind = FrameKind::InputText; header.TextOffset = session->InputSent += units;
                            session->InputFrameUnits = units; selected = true;
                        }
                        if (selected)
                        {
                            header.PayloadLength = static_cast<uint32_t>(payload.size());
                            pending = Frame{header, std::move(payload)}; Rotation = (index+1)%count;
                        }
                    }
                    if (!pending) { Changed.wait_for(lock, std::chrono::milliseconds{30}); continue; }
                    lock.unlock();
                    client.Write(pending->Header, pending->Payload);
                    lock.lock();
                }
            }
            catch (...) { client.Stop(); }
        }
    };

    void ConnectorPipeClient::StartRouting(std::function<void(const ConnectorAvailability&)> availability,
        std::function<void()> present, std::function<void(uint32_t)> stopped)
    {
        auto route = std::make_shared<Routing>();
        route->OnAvailability = std::move(availability); route->OnPresent = std::move(present); route->OnStopped = std::move(stopped);
        {
            std::lock_guard lock{_routingGate};
            Check(!_routing && !IsStopped());
            _routing = route;
        }
        route->Writer = std::thread([keep = shared_from_this(), route] { route->Send(*keep); });
        route->Reader = std::thread([keep = shared_from_this(), route] {
            uint32_t reason = 0;
            try
            {
                while (!route->Stopping)
                {
                    auto frame = keep->Read();
                    const auto& h = frame.Header;
                    if (h.Kind == FrameKind::Availability)
                    {
                        ConnectorAvailability snapshot{Word(frame.Payload) != 0, Word(frame.Payload, 4), h.Generation, h.InvalidationRevision};
                        {
                            std::lock_guard lock{route->Gate};
                            Check(snapshot.InvalidationRevision >= route->Availability.InvalidationRevision &&
                                (snapshot.Available ? snapshot.Generation >= route->HighestGeneration : snapshot.Generation == 0));
                            route->HighestGeneration = (std::max)(route->HighestGeneration, snapshot.Generation);
                            if (!snapshot.Available || snapshot.Generation != route->Availability.Generation ||
                                snapshot.InvalidationRevision != route->Availability.InvalidationRevision)
                                route->Reservations.clear();
                            route->Availability = snapshot;
                            route->ReceivedAvailability = true;
                            for (const auto& session : route->Sessions)
                                if (!snapshot.Available || session->Identity.Generation != snapshot.Generation || session->Identity.InvalidationRevision != snapshot.InvalidationRevision)
                                    Routing::End(session, 7);
                            route->Changed.notify_all();
                        }
                        if (route->OnAvailability) route->OnAvailability(snapshot);
                        continue;
                    }
                    if (h.Kind == FrameKind::PresentWindow) { if (route->OnPresent) route->OnPresent(); continue; }
                    if (h.Kind == FrameKind::CloseCompanion) { reason = Word(frame.Payload); break; }
                    {
                        std::lock_guard lock{route->Gate};
                        Check(h.OpenRequestId <= route->LastRequest);
                        auto it = std::find_if(route->Sessions.begin(), route->Sessions.end(), [&](const auto& s) { return s->Identity.OpenRequestId == h.OpenRequestId; });
                        if (it == route->Sessions.end()) continue;
                        const auto& session = *it;
                        Check(session->Issued && h.Generation == session->Identity.Generation && h.InvalidationRevision == session->Identity.InvalidationRevision);
                        if (h.Kind == FrameKind::OpenResult)
                        {
                            Check(!session->Reserved);
                            if (Word(frame.Payload) == 0)
                            {
                                session->Reserved = true; session->Identity.SessionId = h.SessionId;
                                if (session->Closed) session->ClosePending = true;
                                route->Changed.notify_all(); continue;
                            }
                            Routing::End(session, 2);
                            // A local invalidation/timeout may already have had
                            // its End notice consumed. Publish the definitive
                            // outcome before RemoteEnded permits retirement.
                            session->Notice = ConnectorSessionNotice{ConnectorSessionState::Ended, 2, true, true};
                            session->ClosePending = false; session->RemoteEnded = true;
                        }
                        else
                        {
                            Check(session->Reserved && h.SessionId == session->Identity.SessionId);
                            if (session->Closed && h.Kind != FrameKind::SessionEnded) continue;
                            if (h.Kind == FrameKind::SessionReady)
                            {
                                Check(!session->Ready);
                                session->Ready = true;
                                session->Notice = ConnectorSessionNotice{ConnectorSessionState::Ready, 0, false};
                            }
                            else if (h.Kind == FrameKind::SessionEnded)
                            {
                                const auto endReason = static_cast<uint16_t>(Word(frame.Payload) & 0xffff);
                                const auto discard = (Word(frame.Payload) >> 16) != 0;
                                if (discard) Routing::End(session, endReason);
                                session->Closed = true; session->Ready = false; session->RemoteEnded = true; session->ClosePending = false;
                                session->Input.clear();
                                session->Notice = ConnectorSessionNotice{ConnectorSessionState::Ended, endReason, discard};
                            }
                            else if (h.Kind == FrameKind::InputAccepted)
                            {
                                if (h.TextOffset == session->InputAccepted) continue;
                                Check(session->InputFrameUnits && h.TextOffset == session->InputSent && h.TextOffset > session->InputAccepted);
                                session->Input.erase(0, session->InputFrameUnits); session->InputFrameUnits = 0;
                                session->InputAccepted = h.TextOffset; session->InputProgress = GetTickCount64();
                            }
                            else if (h.Kind == FrameKind::OutputText)
                            {
                                const auto units = frame.Payload.size()/2;
                                Check(session->Ready && units && session->OutputReceived <= UINT64_MAX-units && h.TextOffset == session->OutputReceived+units);
                                Check(session->OutputFrames < 8 && units <= 32768-session->OutputUnits);
                                if (!session->OutputFrames) session->OutputProgress = GetTickCount64();
                                session->OutputReceived = h.TextOffset; session->OutputUnits += units; ++session->OutputFrames;
                                session->Output.push_back(std::move(frame));
                            }
                            else throw std::runtime_error("Unexpected Connector session frame.");
                        }
                        route->Changed.notify_all();
                    }
                }
            }
            catch (...) { }
            keep->Stop();
            if (route->OnStopped) { try { route->OnStopped(reason); } catch (...) { } }
        });
    }

    std::shared_ptr<ConnectorPipeSession> ConnectorPipeClient::RequestOpen(uint32_t columns, uint32_t rows, ConnectorSessionCallbacks callbacks)
    {
        return RequestOpenCore(nullptr, columns, rows, std::move(callbacks));
    }

    std::shared_ptr<ConnectorPipeSession> ConnectorPipeClient::RequestOpen(
        const std::shared_ptr<ConnectorOpenReservation>& reservation, uint32_t columns, uint32_t rows, ConnectorSessionCallbacks callbacks)
    {
        if (!reservation) return {};
        return RequestOpenCore(reservation.get(), columns, rows, std::move(callbacks));
    }

    std::shared_ptr<ConnectorPipeSession> ConnectorPipeClient::RequestOpenCore(const ConnectorOpenReservation* reservation,
        uint32_t columns, uint32_t rows, ConnectorSessionCallbacks callbacks)
    {
        (void)SizePayload(columns, rows);
        std::shared_ptr<Routing> route;
        { std::lock_guard lock{_routingGate}; route = _routing; }
        Check(route != nullptr);
        auto state = std::make_shared<ConnectorPipeSession::State>();
        state->Client = shared_from_this(); state->Callbacks = std::move(callbacks); state->Columns = columns; state->Rows = rows;
        state->Input.reserve(65536);
        // Finish public ownership allocation before publishing an open request.
        // A failed caller must never leave work for the shared writer to issue.
        auto session = std::shared_ptr<ConnectorPipeSession>(new ConnectorPipeSession(state));
        {
            std::lock_guard lock{route->Gate};
            if (IsStopped() || route->Stopping || !route->ReceivedAvailability || !route->Availability.Available) return {};
            if (reservation)
            {
                // Its owned slot is already in the budget. Do not count it a
                // second time or silently reacquire after snapshot invalidation.
                if (reservation->_client.lock().get() != this || !route->Reservations.contains(reservation->_id)) return {};
            }
            else if (!route->HasCapacity()) return {};
            Check(route->LastRequest != UINT64_MAX);
            state->Identity = {FrameKind::OpenRequest, 8, _launch, {}, route->Availability.Generation,
                route->Availability.InvalidationRevision, ++route->LastRequest, 0};
            route->Sessions.push_back(state);
            try
            {
                state->Worker = std::thread([keep = shared_from_this(), route, state] { route->Consume(state); });
            }
            catch (...)
            {
                route->Sessions.pop_back(); // Writer cannot observe it while Gate is held.
                throw;
            }
            if (reservation) route->Reservations.erase(reservation->_id);
            route->CapacityChanged();
        }
        return session;
    }

    std::shared_ptr<ConnectorOpenReservation> ConnectorPipeClient::ReserveOpen()
    {
        std::shared_ptr<Routing> route;
        { std::lock_guard lock{_routingGate}; route = _routing; }
        if (!route) return {};
        // Allocation precedes Gate: every failure unwinds after unlocking it.
        auto reservation = std::shared_ptr<ConnectorOpenReservation>(new ConnectorOpenReservation(weak_from_this()));
        {
            std::lock_guard lock{route->Gate};
            if (IsStopped() || !route->HasCapacity()) return {};
            Check(route->LastReservation != UINT64_MAX);
            const auto id = ++route->LastReservation;
            route->Reservations.insert(id);
            reservation->_id = id;
            route->CapacityChanged();
        }
        return reservation;
    }

    void ConnectorPipeClient::ReleaseOpen(uint64_t id) noexcept
    {
        if (!id) return;
        try
        {
            std::shared_ptr<Routing> route;
            { std::lock_guard lock{_routingGate}; route = _routing; }
            if (!route) return;
            std::lock_guard lock{route->Gate};
            if (route->Reservations.erase(id)) route->CapacityChanged();
        }
        catch (...) { }
    }

    ConnectorOpenReservation::~ConnectorOpenReservation()
    {
        if (const auto client = _client.lock()) client->ReleaseOpen(_id);
    }

    bool ConnectorPipeClient::CanCreateConnection() const noexcept
    {
        try
        {
            std::shared_ptr<Routing> route;
            { std::lock_guard lock{_routingGate}; route = _routing; }
            if (!route) return false;
            std::lock_guard lock{route->Gate};
            return !IsStopped() && route->HasCapacity();
        }
        catch (...) { return false; }
    }

    bool ConnectorPipeClient::TryGetAvailability(ConnectorAvailability& availability) const noexcept
    {
        availability = {};
        try
        {
            std::shared_ptr<Routing> route;
            { std::lock_guard lock{_routingGate}; route = _routing; }
            if (!route) return false;
            std::lock_guard lock{route->Gate};
            if (IsStopped() || route->Stopping || !route->ReceivedAvailability) return false;
            availability = route->Availability;
            return true;
        }
        catch (...) { return false; }
    }

    bool ConnectorPipeSession::TryGetLiveIdentity(ConnectorSessionIdentity& identity) const noexcept
    {
        identity = {};
        try
        {
            const auto client = _state->Client.lock();
            if (!client) return false;
            std::shared_ptr<ConnectorPipeClient::Routing> route;
            { std::lock_guard lock{client->_routingGate}; route = client->_routing; }
            if (!route) return false;
            std::lock_guard lock{route->Gate};
            const auto& current = route->Availability;
            const auto& issued = _state->Identity;
            if (client->IsStopped() || route->Stopping || !route->ReceivedAvailability || !current.Available ||
                !_state->Issued || !_state->Reserved || _state->Closed || issued.SessionId == Uuid{} ||
                issued.Generation != current.Generation || issued.InvalidationRevision != current.InvalidationRevision) return false;
            identity = {issued.SessionId, issued.Generation, issued.InvalidationRevision};
            return true;
        }
        catch (...) { return false; }
    }

    void ConnectorPipeClient::StopRouting() noexcept
    {
        std::lock_guard lock{_routingGate};
        if (_routing) { _routing->Stopping = true; _routing->Changed.notify_all(); }
    }
    void ConnectorPipeClient::JoinRouting() noexcept
    {
        if (!_routing) return;
        const auto join = [](std::thread& thread)
        {
            if (!thread.joinable()) return;
            if (thread.get_id() == std::this_thread::get_id()) thread.detach();
            else thread.join();
        };
        join(_routing->Reader); join(_routing->Writer);
        for (const auto& session : _routing->Sessions) join(session->Worker);
    }
    bool ConnectorPipeSession::QueueInput(std::u16string_view text)
    {
        if (const auto client = _state->Client.lock())
        {
            const auto route = client->_routing;
            std::lock_guard lock{route->Gate};
            if (client->IsStopped() || route->Stopping || !_state->Ready || _state->Closed) return false;
            if (text.size() > 65536-_state->Input.size())
            {
                ConnectorPipeClient::Routing::End(_state, 8); route->Changed.notify_all(); return false;
            }
            if (_state->Input.empty()) _state->InputProgress = GetTickCount64();
            _state->Input.append(text); route->Changed.notify_all(); return true;
        }
        return false;
    }
    void ConnectorPipeSession::Resize(uint32_t columns, uint32_t rows)
    {
        (void)SizePayload(columns, rows);
        if (const auto client = _state->Client.lock())
        {
            const auto route = client->_routing;
            std::lock_guard lock{route->Gate};
            if (_state->Closed || route->Stopping) return;
            _state->Columns = columns; _state->Rows = rows; _state->ResizePending = !_state->OpenPending;
            route->Changed.notify_all();
        }
    }
    void ConnectorPipeSession::Close() noexcept
    {
        try
        {
            if (const auto client = _state->Client.lock())
            {
                const auto route = client->_routing;
                std::unique_lock lock{route->Gate};
                ConnectorPipeClient::Routing::End(_state, 5);
                _state->Callbacks = {}; _state->Notice.reset();
                route->Changed.notify_all();
                if (_state->Worker.get_id() != std::this_thread::get_id())
                    route->Changed.wait(lock, [&] { return _state->ActiveCallbacks == 0; });
            }
        }
        catch (...) { }
    }
    Uuid ConnectorPipeSession::SessionId() const noexcept
    {
        if (const auto client = _state->Client.lock()) { std::lock_guard lock{client->_routing->Gate}; return _state->Identity.SessionId; }
        return {};
    }
    ConnectorPipeSession::~ConnectorPipeSession() { Close(); }
}
