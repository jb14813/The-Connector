#include "pch.h"
#include "ConnectorConnection.h"

namespace Connector::Shell
{
    namespace
    {
        namespace TC = winrt::Microsoft::Terminal::TerminalConnection;
        using ConnectionState = TC::ConnectionState;

        // Private type capability only; it conveys no peer authentication.
        struct __declspec(uuid("0bb1d20c-1bf8-4f4b-a30e-c5e3b4a08b83")) IConnectorIdentity : ::IUnknown
        {
            virtual HRESULT __stdcall CopyIdentity(ConnectorConnectionIdentity* identity) noexcept = 0;
        };

        struct __declspec(uuid("b0ec95b2-cc31-4c8b-9f7d-1946e791af81")) IConnectorAdmission : ::IUnknown
        {
            virtual HRESULT __stdcall AdmissionRefused() noexcept = 0;
        };

        // No WinRT runtimeclass/factory registration: only the native bound
        // factory can construct this existing ITerminalConnection projection.
        class ConnectorConnection : public winrt::implements<ConnectorConnection, TC::ITerminalConnection,
            winrt::cloaked<IConnectorIdentity>, winrt::cloaked<IConnectorAdmission>>
        {
        public:
            ConnectorConnection(std::shared_ptr<ConnectorPipeClient> client, std::shared_ptr<ConnectorOpenReservation> reservation) :
                _client(std::move(client)), _reservation(std::move(reservation))
            {
                if (!_client || _client->IsStopped()) throw winrt::hresult_illegal_method_call();
            }
            ~ConnectorConnection() { Close(); }
            void Initialize(const winrt::Windows::Foundation::Collections::ValueSet& settings)
            {
                if (settings && settings.Size()) throw winrt::hresult_invalid_argument();
            }
            void Start()
            {
                {
                    std::lock_guard lock{_gate};
                    if (_state != ConnectionState::NotConnected) return;
                    _admissionRefused = _client->IsStopped();
                    _state = _admissionRefused ? ConnectionState::Failed : ConnectionState::Connecting;
                }
                NotifyState();
                try
                {
                    const auto weak = get_weak();
                    bool refused = false;
                    {
                        std::lock_guard lock{_gate};
                        if (_state != ConnectionState::Connecting || _session) return;
                        _session = _client->RequestOpen(_reservation, _columns, _rows, {
                            [weak](const auto& notice) { if (const auto self = weak.get()) self->OnState(notice); },
                            [weak](std::u16string_view text) {
                                if (const auto self = weak.get()) self->OnOutput(text);
                                else throw winrt::hresult_illegal_method_call();
                            }});
                        _reservation.reset();
                        refused = !_session;
                        if (refused) { _admissionRefused = true; _state = ConnectionState::Failed; }
                    }
                    if (refused) NotifyState();
                }
                catch (...)
                {
                    {
                        std::lock_guard lock{_gate};
                        _reservation.reset();
                        if (_state == ConnectionState::Connecting)
                        {
                            _admissionRefused = true;
                            _state = ConnectionState::Failed;
                        }
                    }
                    NotifyState();
                }
            }
            void WriteInput(winrt::array_view<const char16_t> data)
            {
                std::shared_ptr<ConnectorPipeSession> session;
                { std::lock_guard lock{_gate}; if (_state != ConnectionState::Connected) return; session = _session; }
                if (session) session->QueueInput({data.data(), data.size()});
            }
            void Resize(uint32_t rows, uint32_t columns)
            {
                // ControlCore attaches before its viewport is initialized and
                // legitimately reports zero. Keep wire dimensions bounded.
                rows = (std::clamp)(rows, uint32_t{1}, uint32_t{4096});
                columns = (std::clamp)(columns, uint32_t{1}, uint32_t{4096});
                std::shared_ptr<ConnectorPipeSession> session;
                {
                    std::lock_guard lock{_gate};
                    if (_state >= ConnectionState::Closing) return;
                    _rows = rows; _columns = columns; session = _session;
                }
                if (session) session->Resize(columns, rows);
            }
            void Close() noexcept
            {
                std::shared_ptr<ConnectorPipeSession> session;
                bool changed = false;
                {
                    std::lock_guard lock{_gate};
                    _explicitlyClosed = true;
                    _reservation.reset();
                    if (_state < ConnectionState::Closing) { _state = ConnectionState::Closing; changed = true; }
                    session = _session;
                }
                if (changed) NotifyState();
                // Never hold our gate while the endpoint drains callbacks. Its
                // consumer may be reentering WriteInput via ControlCore's DSR.
                if (session) session->Close();
                {
                    std::lock_guard lock{_gate};
                    changed = _state == ConnectionState::Closing;
                    if (changed) _state = ConnectionState::Closed;
                }
                if (changed) NotifyState();
            }
            winrt::guid SessionId() const noexcept
            {
                std::shared_ptr<ConnectorPipeSession> session;
                { std::lock_guard lock{_gate}; session = _session; }
                if (!session) return {};
                const auto bytes = session->SessionId();
                winrt::guid result{};
                result.Data1 = (uint32_t{bytes[0]} << 24) | (uint32_t{bytes[1]} << 16) | (uint32_t{bytes[2]} << 8) | bytes[3];
                result.Data2 = static_cast<uint16_t>((uint16_t{bytes[4]} << 8) | bytes[5]);
                result.Data3 = static_cast<uint16_t>((uint16_t{bytes[6]} << 8) | bytes[7]);
                std::copy(bytes.begin()+8, bytes.end(), result.Data4);
                return result;
            }
            HRESULT __stdcall CopyIdentity(ConnectorConnectionIdentity* identity) noexcept override
            {
                if (!identity) return E_POINTER;
                *identity = {};
                try
                {
                    std::lock_guard lock{_gate};
                    if (_explicitlyClosed) return S_FALSE;
                    ConnectorConnectionIdentity snapshot;
                    const auto state = _state.load();
                    if (state == ConnectionState::Connecting || state == ConnectionState::Connected)
                    {
                        ConnectorSessionIdentity live;
                        if (!_session || !_session->TryGetLiveIdentity(live)) return S_FALSE;
                        snapshot.Kind = ConnectorConnectionIdentityKind::Live;
                        snapshot.SessionId = live.SessionId;
                        snapshot.Generation = live.Generation;
                        snapshot.InvalidationRevision = live.InvalidationRevision;
                    }
                    else if (state == ConnectionState::Closed || state == ConnectionState::Failed)
                    {
                        ConnectorAvailability current;
                        if (!_client->TryGetAvailability(current)) return S_FALSE;
                        snapshot.Kind = ConnectorConnectionIdentityKind::Ended;
                        snapshot.InvalidationRevision = current.InvalidationRevision;
                    }
                    else return S_FALSE;
                    snapshot.ProcessId = GetCurrentProcessId();
                    snapshot.LaunchId = _client->LaunchId();
                    snapshot.ContextId = _client->ContextId();
                    *identity = snapshot;
                    return S_OK;
                }
                catch (...) { return E_FAIL; }
            }
            ConnectionState State() const noexcept { return _state.load(); }
            HRESULT __stdcall AdmissionRefused() noexcept override { return _admissionRefused ? S_OK : S_FALSE; }
            winrt::event_token TerminalOutput(const TC::TerminalOutputHandler& handler) { return _output(handler); }
            void TerminalOutput(const winrt::event_token& token)
            {
                ++_outputEpoch;
                _output(token);
            }
            til::typed_event<TC::ITerminalConnection, winrt::Windows::Foundation::IInspectable> StateChanged;
        private:
            void NotifyState() noexcept
            {
                try { StateChanged.raise(*this, nullptr); } catch (...) { }
            }
            void OnState(const ConnectorSessionNotice& notice)
            {
                {
                    std::lock_guard lock{_gate};
                    if (_explicitlyClosed) return;
                    if (notice.State == ConnectorSessionState::Ended && notice.AdmissionRefused)
                    {
                        // Local End may precede the definitive OpenResult. A
                        // retained view needs one new outcome notification,
                        // without resurrecting its terminal connection state.
                        if (_admissionRefused.exchange(true)) return;
                        if (_state < ConnectionState::Closing) _state = ConnectionState::Failed;
                    }
                    else if (_state >= ConnectionState::Closing) return;
                    else if (notice.State == ConnectorSessionState::Ready) _state = ConnectionState::Connected;
                    else if (notice.State == ConnectorSessionState::Ended)
                    {
                        _state = notice.Reason == 1 || notice.Reason == 5 || notice.Reason == 6 || notice.Reason == 7 ? ConnectionState::Closed : ConnectionState::Failed;
                    }
                    else return;
                }
                NotifyState();
            }
            void OnOutput(std::u16string_view text)
            {
                const auto epoch = _outputEpoch.load();
                if (_state != ConnectionState::Connected || _client->IsStopped() || !_output) throw winrt::hresult_illegal_method_call();
                _output.raise(winrt::hstring{reinterpret_cast<const wchar_t*>(text.data()), static_cast<uint32_t>(text.size())});
                // A revoked/missing/closing consumer is not a receipt. The
                // endpoint catches this failure and discards without credit.
                if (_state != ConnectionState::Connected || _client->IsStopped() || epoch != _outputEpoch.load()) throw winrt::hresult_illegal_method_call();
            }
            const std::shared_ptr<ConnectorPipeClient> _client;
            mutable std::mutex _gate;
            std::shared_ptr<ConnectorPipeSession> _session;
            std::shared_ptr<ConnectorOpenReservation> _reservation;
            bool _explicitlyClosed = false;
            std::atomic<bool> _admissionRefused = false;
            std::atomic<ConnectionState> _state = ConnectionState::NotConnected;
            uint32_t _columns = 80, _rows = 24;
            til::event<TC::TerminalOutputHandler> _output;
            std::atomic<uint64_t> _outputEpoch = 0;
        };

        std::mutex bindingGate;
        std::weak_ptr<ConnectorPipeClient> boundClient;
        bool everBound = false;
    }

    bool TryGetConnectorConnectionIdentity(
        const winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection& connection,
        ConnectorConnectionIdentity& identity) noexcept
    {
        identity = {};
        try
        {
            // Query arbitrary connections before taking any adapter/route lock.
            const auto capability = connection.try_as<IConnectorIdentity>();
            ConnectorConnectionIdentity snapshot;
            if (!capability || capability->CopyIdentity(&snapshot) != S_OK) return false;
            identity = snapshot;
            return true;
        }
        catch (...) { return false; }
    }

    bool IsConnectorAdmissionRefused(const winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection& connection) noexcept
    {
        try
        {
            const auto capability = connection.try_as<IConnectorAdmission>();
            return capability && capability->AdmissionRefused() == S_OK;
        }
        catch (...) { return false; }
    }

    void BindConnectorClient(const std::shared_ptr<ConnectorPipeClient>& client)
    {
        if (!client || client->IsStopped()) throw winrt::hresult_illegal_method_call();
        std::lock_guard lock{bindingGate};
        if (everBound || client->IsStopped()) throw winrt::hresult_illegal_method_call();
        boundClient = client;
        everBound = true;
    }
    winrt::Microsoft::Terminal::TerminalConnection::ITerminalConnection CreateConnectorConnection()
    {
        std::shared_ptr<ConnectorPipeClient> client;
        { std::lock_guard lock{bindingGate}; client = boundClient.lock(); }
        if (!client || client->IsStopped()) throw winrt::hresult_illegal_method_call();
        auto reservation = client->ReserveOpen();
        if (!reservation) return nullptr;
        return winrt::make<ConnectorConnection>(std::move(client), std::move(reservation));
    }
}
