// Non-shipped imported-DLL capability/state fixture. No XAML or TAEF activation.
extern "C" __declspec(dllexport) int RunConnectorIdentityFixture(
    const std::shared_ptr<::Connector::Shell::ConnectorPipeClient>* owner, const wchar_t* imagePath) noexcept
{
    using namespace ::Connector::Shell;
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment = wil::scope_exit([] { winrt::uninit_apartment(); });
        const std::wstring image{imagePath};
        const auto require = [](bool value, const char* message) { if (!value) throw std::runtime_error(message); };
        const auto marker = [&](const wchar_t* suffix, const char* value) { std::ofstream file(std::filesystem::path(image+suffix)); file << value; };
        const auto waitFor = [&](const auto& predicate) {
            const auto deadline = GetTickCount64()+5000;
            while (!predicate() && GetTickCount64()<deadline) Sleep(5);
            require(predicate(), "Identity fixture condition timed out");
        };
        require(owner && *owner, "Missing authenticated client");
        const auto client = *owner;
        std::atomic<bool> available = false;
        const auto drain = wil::scope_exit([&] { client->WaitForStopped(); });
        const auto module = GetModuleHandleW(L"TerminalConnection.dll");
        using Query = bool(*)(const TerminalConnection::ITerminalConnection&, ConnectorConnectionIdentity&) noexcept;
        const auto query = reinterpret_cast<Query>(GetProcAddress(module, "TryGetConnectorConnectionIdentity"));
        const auto rejects = [&](const TerminalConnection::ITerminalConnection& connection) {
            ConnectorConnectionIdentity result;
            result.Kind = ConnectorConnectionIdentityKind::Live; result.ProcessId = 123;
            result.LaunchId.fill(1); result.ContextId.fill(2); result.SessionId.fill(3);
            result.Generation = 99; result.InvalidationRevision = 88;
            require(!query(connection,result), "Ineligible identity was accepted");
            require(result.Kind == ConnectorConnectionIdentityKind::None && result.ProcessId == 0 &&
                result.LaunchId == Uuid{} && result.ContextId == Uuid{} && result.SessionId == Uuid{} &&
                result.Generation == 0 && result.InvalidationRevision == 0, "Failed query retained stale output");
        };
        BindConnectorClient(client);
        auto failedBeforeRouting = CreateConnectorConnection();
        require(!failedBeforeRouting, "Unknown availability created an unopened view");
        // For the old DLL the capability assertion below is deliberately delayed
        // until a genuine owner reservation is observed, never a silent false result.
        if (query) rejects(failedBeforeRouting); // no Availability has been read yet
        client->StartRouting([&](const auto& state) { available = state.Available; }, [] {}, [](uint32_t) {});
        waitFor([&] { return available.load(); });
        auto first = CreateConnectorConnection();
        auto notStarted = CreateConnectorConnection();
        const auto cleanup = wil::scope_exit([&] { first.Close(); notStarted.Close(); });
        first.Start();
        waitFor([&] { return first.SessionId() != winrt::guid{}; });
        require(first.State() == TerminalConnection::ConnectionState::Connecting, "Reservation was not held before Ready");
        { std::ofstream file(std::filesystem::path(image+L".ready")); file << GetCurrentProcessId(); }
        marker(L".identity-reserved", "real-reserved-before-ready");
        require(query != nullptr, "Missing runtime identity-query capability after real reservation");
        rejects(nullptr); rejects(notStarted);
        notStarted.Close(); // its new pre-layout permit must not occupy sentinel capacity
        // A genuine foreign ITerminalConnection, created via this already-loaded
        // DLL's normal activation factory (no registration or local process).
        using Factory = HRESULT(WINAPI*)(HSTRING, void**);
        const auto factoryEntry = reinterpret_cast<Factory>(GetProcAddress(module,"DllGetActivationFactory"));
        require(factoryEntry != nullptr, "Missing existing DLL activation factory");
        winrt::Windows::Foundation::IActivationFactory factory{nullptr};
        const winrt::hstring echoName{L"Microsoft.Terminal.TerminalConnection.EchoConnection"};
        winrt::check_hresult(factoryEntry(static_cast<HSTRING>(winrt::get_abi(echoName)),winrt::put_abi(factory)));
        auto echo = factory.ActivateInstance<TerminalConnection::ITerminalConnection>();
        rejects(echo); echo.Close();
        const auto check = [&](const TerminalConnection::ITerminalConnection& connection, ConnectorConnectionIdentityKind kind) {
            ConnectorConnectionIdentity identity;
            require(query(connection,identity), "Expected eligible real identity");
            require(identity.Kind == kind && identity.ProcessId == GetCurrentProcessId() &&
                identity.ContextId == client->ContextId() && identity.LaunchId == client->LaunchId(), "Identity owner mismatch");
            if (kind == ConnectorConnectionIdentityKind::Ended)
                require(identity.SessionId == Uuid{} && identity.Generation == 0, "Ended fabricated a live association");
            return identity;
        };
        const auto reserved = check(first,ConnectorConnectionIdentityKind::Live);
        require(reserved.Generation == 1 && reserved.InvalidationRevision == 0 && reserved.SessionId != Uuid{}, "Initial association mismatch");
        rejects(failedBeforeRouting);
        marker(L".identity-live", "reserved-live");
        waitFor([&] { return first.State() == TerminalConnection::ConnectionState::Connected; });
        const auto ready = check(first,ConnectorConnectionIdentityKind::Live);
        require(ready.SessionId == reserved.SessionId && ready.Generation == reserved.Generation &&
            ready.InvalidationRevision == reserved.InvalidationRevision, "Ready changed the association");
        for(unsigned i=0;i<100;++i) check(first,ConnectorConnectionIdentityKind::Live);
        marker(L".identity-ready", "ready-identity-stable");
        waitFor([&] { return first.State() >= TerminalConnection::ConnectionState::Closed; });
        const auto ended = check(first,ConnectorConnectionIdentityKind::Ended);
        require(ended.InvalidationRevision == 0 && first.SessionId() != winrt::guid{}, "Historical ID/ended revision mismatch");
        marker(L".identity-ended", "ended-not-live");
        // Three fresh live records prove the first endpoint record retired;
        // retaining it would make the third real RequestOpen refuse at the cap.
        std::vector<TerminalConnection::ITerminalConnection> sentinels;
        const auto closeSentinels = wil::scope_exit([&] { for(const auto& sentinel:sentinels) sentinel.Close(); });
        const auto retirementDeadline=GetTickCount64()+5000;
        while(sentinels.size()<3)
        {
            require(GetTickCount64()<retirementDeadline,"Ended endpoint record did not retire");
            auto sentinel=CreateConnectorConnection();
            if (!sentinel) { Sleep(5); continue; }
            sentinel.Start();
            // Terminal state publication precedes WorkerFinished and the
            // writer's erase. Retry only local no-session capacity refusals;
            // keep accepted candidates and still require exactly four opens.
            if(sentinel.State()==TerminalConnection::ConnectionState::Failed)
            {
                require(sentinel.SessionId()==winrt::guid{},"Sentinel failed after acquiring a session");
                sentinel.Close(); Sleep(5); continue;
            }
            sentinels.push_back(sentinel);
        }
        waitFor([&] { return std::all_of(sentinels.begin(),sentinels.end(),[](const auto& c) { return c.State()==TerminalConnection::ConnectionState::Connected; }); });
        check(first,ConnectorConnectionIdentityKind::Ended);
        marker(L".identity-retired", "old-ended-record-retired");
        waitFor([&] { ConnectorConnectionIdentity value; return query(first,value) && value.InvalidationRevision==1; });
        const auto disconnected = check(first,ConnectorConnectionIdentityKind::Ended);
        require(disconnected.InvalidationRevision == 1, "Ended did not observe new unavailable revision");
        ConnectorAvailability unavailable;
        require(client->TryGetAvailability(unavailable) && !unavailable.Available && unavailable.Generation==0 &&
            unavailable.InvalidationRevision==1,"Received unavailable snapshot was treated as unknown");
        waitFor([&] { return std::all_of(sentinels.begin(),sentinels.end(),[](const auto& c) { return c.State()>=TerminalConnection::ConnectionState::Closed; }); });
        for(const auto& sentinel:sentinels) check(sentinel,ConnectorConnectionIdentityKind::Ended);
        auto refused = CreateConnectorConnection();
        require(!refused, "Unavailable owner created an unopened view");
        rejects(refused);
        first.Close(); rejects(first); // Close after remotely Ended still revokes
        marker(L".identity-unavailable", "received-unavailable-retained-ended");
        waitFor([&] { return std::filesystem::exists(image+L".identity-stop"); });
        client->Stop(); rejects(refused); rejects(sentinels[0]);
        marker(L".done", "identity-state-contract");
        return 0;
    }
    catch(const std::exception& error)
    {
        std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file << error.what();
        return 81;
    }
    catch(...)
    {
        std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file << "Identity fixture native exception";
        return 82;
    }
}
