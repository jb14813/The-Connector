#include "ConnectorIdentityFixture.inc"
#include "ConnectorIdentityBoundaryFixture.inc"
#include "ConnectorCapacityFixture.inc"

// Test-DLL-only bridge, called on an owning STA by the recorded-trust peer.
// No WEX/TAEF assertion or logger state is used outside the TAEF runner.
int ControlCoreTests::RunConnectorAdapterFixture(const wchar_t* imagePath) noexcept
{
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment = wil::scope_exit([] { winrt::uninit_apartment(); });
        const std::wstring image{imagePath};
        const bool stateClose = std::filesystem::path(image).stem() == L"host-adapter-state-close";
        const bool revoked = std::filesystem::path(image).stem() == L"host-adapter-invalidate" ||
                             std::filesystem::path(image).stem() == L"host-adapter-shared-stop";
        const auto require = [](bool value) { if (!value) throw std::runtime_error("Connector adapter fixture condition failed."); };
        const auto marker = [&](const wchar_t* suffix, const char* value) { std::ofstream file(std::filesystem::path(image+suffix)); file << value; };
        const auto waitFor = [&](const auto& predicate, uint64_t milliseconds = 5000) {
            const auto deadline = GetTickCount64()+milliseconds;
            while (!predicate() && GetTickCount64()<deadline) Sleep(5);
            require(predicate());
        };
        std::wstring loaded(32768, L'\0');
        loaded.resize(GetModuleFileNameW(GetModuleHandleW(L"TerminalConnection.dll"), loaded.data(), static_cast<DWORD>(loaded.size())));
        require(std::filesystem::equivalent(loaded, std::filesystem::path(image).parent_path()/L"TerminalConnection.dll"));
        { std::ofstream file(std::filesystem::path(image+L".core-module")); file << std::filesystem::path(loaded); }

        auto first = ::Connector::Shell::CreateConnectorConnection();
        marker(L".phase", "first-factory");
        auto second = ::Connector::Shell::CreateConnectorConnection();
        marker(L".phase", "second-factory");
        const auto settings = winrt::make_self<MockControlSettings>();
        auto core = winrt::make_self<Control::implementation::ControlCore>(*settings, *settings, first);
        marker(L".phase", "core-created");
        core->_inUnitTests = true;
        // Captured storage outlives quiescence even when a branch assertion or
        // timeout throws; event revocation alone is not an in-flight barrier.
        std::mutex textGate;
        std::wstring received;
        unsigned callbacks = 0;
        std::atomic<unsigned> connected = 0, output = 0, outputs = 0;
        std::atomic<bool> releaseCallbacks = false;
        const auto cleanup = wil::scope_exit([&] { releaseCallbacks = true; core->Close(); second.Close(); });
        core->Initialize(270, 380, 1.0);
        marker(L".phase", "core-initialized");
        require(core->_initializedTerminal);
        const auto mode = std::filesystem::path(image).stem().wstring();
        if (mode == L"host-adapter-pending-cancel")
        {
            const auto stateToken = first.StateChanged([&](const auto&, const auto&) {
                if (first.State() == TerminalConnection::ConnectionState::Connected) ++connected;
            });
            const auto textToken = first.TerminalOutput([&](const winrt::hstring&) { ++output; });
            const auto subscriptions = wil::scope_exit([&] { first.StateChanged(stateToken); first.TerminalOutput(textToken); });
            first.Resize(24, 80); first.Start();
            { std::ofstream file(std::filesystem::path(image+L".ready")); file << GetCurrentProcessId(); }
            waitFor([&] { return std::filesystem::exists(image+L".cancel"); });
            core->Close();
            first.Start(); first.WriteInput(winrt::array_view<const char16_t>{u"forbidden", 9});
            marker(L".closed", "canceled-before-ready");
            waitFor([&] { return std::filesystem::exists(image+L".released"); });
            require(connected == 0 && output == 0 && first.State() == TerminalConnection::ConnectionState::Closed);
            marker(L".done", "late-constructor-cannot-revive-adapter");
            waitFor([&] { return std::filesystem::exists(image+L".accepted"); });
            return 0;
        }
        if (mode == L"host-adapter-eof" || mode == L"host-adapter-read-error")
        {
            const auto textToken = first.TerminalOutput([&](const winrt::hstring& text) {
                std::lock_guard lock{textGate}; received.append(text.data(), text.size()); ++callbacks;
            });
            const auto otherToken = second.TerminalOutput([&](const winrt::hstring& text) {
                require(text == L"other"); marker(L".other", "parsed");
            });
            const auto subscriptions = wil::scope_exit([&] { first.TerminalOutput(textToken); second.TerminalOutput(otherToken); });
            first.Resize(24, 80); first.Start(); second.Start();
            waitFor([&] { return first.State() == TerminalConnection::ConnectionState::Connected && second.State() == TerminalConnection::ConnectionState::Connected; });
            { std::ofstream file(std::filesystem::path(image+L".ready")); file << GetCurrentProcessId(); }
            const auto expectedState = mode == L"host-adapter-eof" ? TerminalConnection::ConnectionState::Closed : TerminalConnection::ConnectionState::Failed;
            waitFor([&] { return first.State() == expectedState; });
            {
                std::lock_guard lock{textGate};
                const auto expected = std::wstring{L"parsed"} + std::wstring(40000, L'x') + std::wstring{wchar_t{0}, wchar_t{0xd83d}, wchar_t{0xde00}} + L"tail";
                require(received == expected && callbacks >= 10);
            }
            const auto rendered = core->ReadEntireBuffer();
            require(std::wstring_view{rendered}.find(L"tail") != std::wstring_view::npos);
            first.Start(); first.WriteInput(winrt::array_view<const char16_t>{u"forbidden", 9});
            second.WriteInput(winrt::array_view<const char16_t>{u"still-live", 10});
            marker(L".done", "actual-adapter-nul-final-drain-no-restart");
            waitFor([&] { return std::filesystem::exists(image+L".accepted"); });
            core->Close();
            return 0;
        }
        const auto outputToken = first.TerminalOutput([&](const winrt::hstring& text) {
            require(++outputs == 1 && text.size() == 4096);
            // Subscription is installed after ControlCore's actual handler.
            // Its buffer, plus the broker-observed DSR response, proves order.
            require(core->ReadEntireBuffer().starts_with(L"parsed"));
            marker(L".parsed", "real-core");
            waitFor([&] { return releaseCallbacks || std::filesystem::exists(image+L".release"); }, 10000);
            marker(L".callback-exited", "output-returning");
        });
        const auto stateToken = first.StateChanged([&](const auto&, const auto&) {
            if (stateClose && first.State() == TerminalConnection::ConnectionState::Connected)
            {
                marker(L".state-blocked", "connected-callback");
                waitFor([&] { return releaseCallbacks || std::filesystem::exists(image+L".release"); }, 10000);
            }
        });
        const auto otherToken = second.TerminalOutput([&](const winrt::hstring& text) {
            require(text == L"other"); marker(L".other", "parsed");
        });
        const auto subscriptions = wil::scope_exit([&] { first.TerminalOutput(outputToken); first.StateChanged(stateToken); second.TerminalOutput(otherToken); });
        first.WriteInput(winrt::array_view<const char16_t>{u"before-ready", 12});
        first.Resize(24, 80);
        first.Start(); first.Start(); second.Start();
        waitFor([&] { return first.State() == TerminalConnection::ConnectionState::Connected && second.State() == TerminalConnection::ConnectionState::Connected; });
        first.Resize(31, 101);
        { std::ofstream file(std::filesystem::path(image+L".ready")); file << GetCurrentProcessId(); }
        waitFor([&] { return std::filesystem::exists(image+L".canclose"); });
        if (mode == L"host-adapter-invalidate")
        {
            // Observe native revocation before either adapter's explicit Close
            // can manufacture the expected terminal state.
            waitFor([&] { return second.State() == TerminalConnection::ConnectionState::Closed; });
            marker(L".native-invalidated", "second-closed-without-Close");
            waitFor([&] { return std::filesystem::exists(image+L".release"); });
            waitFor([&] { return first.State() == TerminalConnection::ConnectionState::Closed; });
            require(outputs == 1);
            marker(L".native-ended", "first-closed-after-callback-before-Close");
        }
        core->Close(); // owning STA; must not return while actual callback is blocked
        marker(L".closed", "returned");
        { std::ofstream file(std::filesystem::path(image+L".closed-observation")); file << "outputs=" << outputs.load() << ";state=" << static_cast<int>(first.State()); }
        require(outputs == (stateClose ? 0u : 1u) && first.State() == TerminalConnection::ConnectionState::Closed);
        first.Start(); // never a second open
        first.WriteInput(winrt::array_view<const char16_t>{u"forbidden", 9});
        second.WriteInput(winrt::array_view<const char16_t>{revoked ? u"forbidden!" : u"still-live", 10});
        marker(L".done", "core-quiesced");
        waitFor([&] { return std::filesystem::exists(image+L".accepted"); });
        return 0;
    }
    catch (...) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file << static_cast<int32_t>(winrt::to_hresult()); return 60; }
}
