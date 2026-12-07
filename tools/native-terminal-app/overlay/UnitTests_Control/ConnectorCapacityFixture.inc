// Issued old association is locally ended before its definitive remote refusal.
// Both callbacks and queries are from the actual imported adapter/endpoint.
extern "C" __declspec(dllexport) int RunConnectorLateCapacityRefusalFixture(
    const std::shared_ptr<::Connector::Shell::ConnectorPipeClient>* owner, const wchar_t* imagePath) noexcept
{
    using namespace ::Connector::Shell;
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment=wil::scope_exit([] { winrt::uninit_apartment(); });
        const auto client=*owner;
        const std::wstring image{imagePath};
        const auto require=[](bool value,const char* message) { if(!value) throw std::runtime_error(message); };
        const auto marker=[&](const wchar_t* suffix) { std::ofstream file(std::filesystem::path(image+suffix)); file<<"observed"; };
        const auto waitFor=[&](const auto& predicate) {
            const auto deadline=GetTickCount64()+5000;
            while(!predicate() && GetTickCount64()<deadline) Sleep(5);
            require(predicate(),"Late refusal condition timed out");
        };
        std::atomic<int64_t> revision=0;
        std::atomic<unsigned> retainedEvents=0, closedEvents=0;
        TerminalConnection::ITerminalConnection retained{nullptr}, closed{nullptr};
        const auto cleanup=wil::scope_exit([&] {
            if(retained) retained.Close();
            if(closed) closed.Close();
            client->WaitForStopped();
        });
        BindConnectorClient(client);
        client->StartRouting([&](const auto& snapshot) { revision=snapshot.InvalidationRevision; },[] {},[](uint32_t) {});
        marker(L".capacity-routing");
        waitFor([&] { return revision==4; });
        retained=CreateConnectorConnection(); closed=CreateConnectorConnection();
        require(retained && closed,"Missing actual pending admissions");
        retained.StateChanged([&](auto&&,auto&&) { ++retainedEvents; });
        closed.StateChanged([&](auto&&,auto&&) { ++closedEvents; });
        retained.Start(); closed.Start();
        waitFor([&] { return retained.State()==TerminalConnection::ConnectionState::Closed &&
            closed.State()==TerminalConnection::ConnectionState::Closed && retainedEvents>=2 && closedEvents>=2; });
        require(!IsConnectorAdmissionRefused(retained) && !IsConnectorAdmissionRefused(closed) &&
            retained.SessionId()==winrt::guid{} && closed.SessionId()==winrt::guid{},
            "Local invalidation fabricated an admission refusal or session");
        const auto retainedBefore=retainedEvents.load();
        closed.Close();
        const auto closedBefore=closedEvents.load();
        marker(L".capacity-local-end-consumed");
        waitFor([&] { return revision==6; });
        waitFor([&] { return IsConnectorAdmissionRefused(retained) && retainedEvents>retainedBefore; });
        require(retained.State()==TerminalConnection::ConnectionState::Closed && retained.SessionId()==winrt::guid{},
            "Late refusal resurrected retained state");
        require(!IsConnectorAdmissionRefused(closed) && closedEvents==closedBefore,
            "Late result restored explicitly closed adapter callbacks");
        const char16_t input[]{u'x'};
        retained.WriteInput(input);
        marker(L".capacity-late-observed");
        marker(L".done");
        return 0;
    }
    catch(const std::exception& error) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file<<error.what(); return 91; }
    catch(...) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file<<"Late refusal native exception"; return 92; }
}

// Real owner result below the imported adapter. The server deliberately withholds
// the next count snapshot, never fabricates a successful owner reservation.
extern "C" __declspec(dllexport) int RunConnectorCapacityRefusalFixture(
    const std::shared_ptr<::Connector::Shell::ConnectorPipeClient>* owner, const wchar_t* imagePath) noexcept
{
    using namespace ::Connector::Shell;
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment=wil::scope_exit([] { winrt::uninit_apartment(); });
        const auto client=*owner;
        const std::wstring image{imagePath};
        const auto require=[](bool value,const char* message) { if(!value) throw std::runtime_error(message); };
        const auto marker=[&](const wchar_t* suffix) { std::ofstream file(std::filesystem::path(image+suffix)); file<<"observed"; };
        const auto waitFor=[&](const auto& predicate) {
            const auto deadline=GetTickCount64()+7000;
            while(!predicate() && GetTickCount64()<deadline) Sleep(5);
            require(predicate(),"Capacity refusal condition timed out");
        };
        std::atomic<bool> known=false;
        std::vector<TerminalConnection::ITerminalConnection> held;
        const auto cleanup=wil::scope_exit([&] {
            for(const auto& connection:held) if(connection) connection.Close();
            client->WaitForStopped();
        });
        BindConnectorClient(client);
        client->StartRouting([&](const auto& snapshot) { known=snapshot.Available; },[] {},[](uint32_t) {});
        marker(L".capacity-routing");
        waitFor([&] { return known.load(); });
        const auto create=[&] {
            auto connection=CreateConnectorConnection();
            require(connection!=nullptr,"Expected available real factory admission");
            held.push_back(connection); connection.Start(); return connection;
        };
        auto a=create(); auto b=create();
        waitFor([&] { return a.State()==TerminalConnection::ConnectionState::Connected && b.State()==TerminalConnection::ConnectionState::Connected; });
        waitFor([&] { ConnectorAvailability raw; return client->TryGetAvailability(raw) && raw.ReservedCount==2; });
        a.Close(); marker(L".capacity-a-closed");
        waitFor([&] { return std::filesystem::exists(image+L".capacity-physical-held"); });
        auto c=create();
        // Native A's Closed callback can precede worker retirement. Keep C and
        // retry only a locally refused unstarted D until that actual retirement.
        TerminalConnection::ITerminalConnection d{nullptr};
        waitFor([&] { if(!d) d=CreateConnectorConnection(); return d!=nullptr; });
        held.push_back(d); d.Start();
        waitFor([&] { return c.State()==TerminalConnection::ConnectionState::Connected && d.State()==TerminalConnection::ConnectionState::Failed; });
        require(d.SessionId()==winrt::guid{},"Refused D unexpectedly acquired a session");
        marker(L".capacity-definitive-refusal");
        using Query=bool(*)(const TerminalConnection::ITerminalConnection&) noexcept;
        const auto query=reinterpret_cast<Query>(GetProcAddress(GetModuleHandleW(L"TerminalConnection.dll"),"IsConnectorAdmissionRefused"));
        require(query!=nullptr,"Missing admission-refusal observation after real physical-capacity refusal");
        require(query(d) && !query(a) && !query(b) && !query(c) && !query(nullptr),
            "Actual refusal outcome confused with owned or closed session");
        d.Close();
        require(query(d),"Internal Close lost definitive admission outcome");
        marker(L".capacity-refusal-observed");
        waitFor([&] { return std::filesystem::exists(image+L".capacity-physical-released"); });
        waitFor([&] { return c.State()==TerminalConnection::ConnectionState::Failed; });
        require(!query(c),"Reserved read failure classified as admission refusal");
        marker(L".capacity-read-retained");
        waitFor([&] { ConnectorAvailability raw; return client->TryGetAvailability(raw) && raw.ReservedCount==1; });
        auto e=create();
        waitFor([&] { return e.State()==TerminalConnection::ConnectionState::Failed; });
        require(e.SessionId()!=winrt::guid{} && !query(e),"Reserved SSH open failure classified as admission refusal");
        require(b.State()==TerminalConnection::ConnectionState::Connected,"Refusal disrupted another live session");
        marker(L".done");
        return 0;
    }
    catch(const std::exception& error) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file<<error.what(); return 89; }
    catch(...) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file<<"Capacity refusal native exception"; return 90; }
}

// Actual imported factory/endpoint, scripted authenticated server below admission.
// No XAML, physical SSH or production signed-launch claim.
extern "C" __declspec(dllexport) int RunConnectorCapacityFixture(
    const std::shared_ptr<::Connector::Shell::ConnectorPipeClient>* owner, const wchar_t* imagePath) noexcept
{
    using namespace ::Connector::Shell;
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment = wil::scope_exit([] { winrt::uninit_apartment(); });
        const auto client = *owner;
        const std::wstring image{imagePath};
        const auto require = [](bool value, const char* message) { if (!value) throw std::runtime_error(message); };
        const auto marker = [&](const wchar_t* suffix) { std::ofstream file(std::filesystem::path(image+suffix)); file << "observed"; };
        const auto waitFor = [&](const auto& predicate) {
            const auto deadline = GetTickCount64()+5000;
            while (!predicate() && GetTickCount64()<deadline) Sleep(5);
            require(predicate(), "Capacity fixture condition timed out");
        };
        std::atomic<unsigned> notifications=0;
        std::atomic<bool> known=false, callbackQueryFailed=false;
        std::vector<TerminalConnection::ITerminalConnection> held;
        std::vector<TerminalConnection::ITerminalConnection> raced(16, nullptr);
        std::vector<std::jthread> workers;
        std::atomic<unsigned> arrived=0, accepted=0, unexpected=0;
        std::atomic<bool> go=false;
        // Storage outlives worker joins, adapter Close and route quiescence.
        const auto cleanup=wil::scope_exit([&] {
            go=true;
            for (auto& worker:workers) if (worker.joinable()) worker.join();
            for (const auto& connection:raced) if (connection) connection.Close();
            for (const auto& connection:held) if (connection) connection.Close();
            client->WaitForStopped();
        });
        BindConnectorClient(client);
        client->StartRouting([&](const ConnectorAvailability&) {
            ConnectorAvailability raw;
            if (!client->TryGetAvailability(raw)) callbackQueryFailed=true;
            known=true; ++notifications;
        }, [] {}, [](uint32_t) {});
        marker(L".capacity-routing");
        waitFor([&] { return known.load(); });
        ConnectorAvailability raw;
        require(client->TryGetAvailability(raw) && raw.Available && raw.Generation==8 &&
            raw.InvalidationRevision==4, "Missing authentic initial availability");
        const bool remote = std::filesystem::path(image).stem()==L"host-adapter-capacity-snapshot";
        const unsigned slots=remote?1:3;
        require(raw.ReservedCount==(remote?2u:0u), "Unexpected remote reservation fixture");
        for (unsigned i=0; i<slots; ++i)
        {
            auto connection=CreateConnectorConnection();
            require(connection && connection.State()==TerminalConnection::ConnectionState::NotConnected,
                "Available pre-Start capacity refused or started early");
            held.push_back(connection);
        }
        auto fourth=CreateConnectorConnection();
        if (fourth) { held.push_back(fourth); }
        require(!fourth, "Factory admitted beyond shared capacity before Start");
        require(!client->RequestOpen(80,24,{}), "Direct RequestOpen ignored outstanding factory reservations");
        require(client->TryGetAvailability(raw) && raw.ReservedCount==(remote?2u:0u),
            "Local capacity rewrote raw remote availability");
        marker(L".capacity-held");
        const auto beforeRelease=notifications.load();
        held.back().Close(); held.pop_back();
        waitFor([&] { return notifications.load()>beforeRelease; });
        auto replacement=CreateConnectorConnection();
        require(replacement!=nullptr, "Explicit pre-Start Close leaked capacity");
        held.push_back(replacement); replacement=nullptr;
        // Last projected reference destruction must also release an unused slot.
        held.pop_back();
        {
            auto temporary=CreateConnectorConnection();
            require(temporary!=nullptr, "Destructor did not release pending admission");
        }
        try
        {
            auto temporary=CreateConnectorConnection();
            require(temporary!=nullptr, "Pre-construction exception prerequisite failed");
            throw std::runtime_error("test-owned construction unwind");
        }
        catch (const std::runtime_error& error)
        {
            require(std::string_view{error.what()}=="test-owned construction unwind", error.what());
        }
        for (size_t i=0; i<raced.size(); ++i)
        {
            workers.emplace_back([&, i](std::stop_token cancel) {
                try {
                    winrt::init_apartment(winrt::apartment_type::multi_threaded);
                    const auto apartment=wil::scope_exit([] { winrt::uninit_apartment(); });
                    ++arrived;
                    while (!go && !cancel.stop_requested()) Sleep(0);
                    if (cancel.stop_requested()) return;
                    raced[i]=CreateConnectorConnection();
                    if (raced[i]) ++accepted;
                } catch (...) { ++unexpected; }
            });
        }
        waitFor([&] { return arrived.load()==raced.size(); });
        go=true;
        for (auto& worker:workers) worker.join();
        require(accepted==1 && unexpected==0, "Concurrent pre-layout factory calls overbooked capacity");
        for (auto& connection:raced) if (connection) { held.push_back(connection); connection=nullptr; }
        require(!callbackQueryFailed, "Capacity notification held route lock or lost raw availability");
        marker(L".capacity-raced");
        // A revision change retires unstarted permits but cannot silently rebind them.
        waitFor([&] { ConnectorAvailability current; return client->TryGetAvailability(current) && current.Generation==9 && current.InvalidationRevision==5; });
        for (const auto& connection:held)
        {
            connection.Start();
            require(connection.State()==TerminalConnection::ConnectionState::Failed && connection.SessionId()==winrt::guid{},
                "Stale pre-Start reservation issued in a new generation");
        }
        held.clear();
        for (unsigned i=0;i<3;++i)
        {
            auto connection=CreateConnectorConnection();
            require(connection!=nullptr, "Revision invalidation leaked pending capacity");
            held.push_back(connection);
        }
        require(!CreateConnectorConnection(), "Post-invalidation capacity exceeded three");
        marker(L".capacity-stale");
        waitFor([&] { ConnectorAvailability current; return client->TryGetAvailability(current) && !current.Available && current.InvalidationRevision==6; });
        require(!CreateConnectorConnection(), "Unavailable owner admitted a shell");
        for (const auto& connection:held) connection.Close();
        require(!callbackQueryFailed, "Capacity callback query failed");
        marker(L".done");
        return 0;
    }
    catch (const std::exception& error) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file<<error.what(); return 87; }
    catch (...) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file<<"Capacity native exception"; return 88; }
}
