// Actual imported adapter, with the existing authenticated fixture server
// controlling frame delivery. No SSH-owner or XAML claim for these boundaries.
extern "C" __declspec(dllexport) int RunConnectorIdentityBoundaryFixture(
    const std::shared_ptr<::Connector::Shell::ConnectorPipeClient>* owner, const wchar_t* imagePath) noexcept
{
    using namespace ::Connector::Shell;
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment = wil::scope_exit([] { winrt::uninit_apartment(); });
        const std::wstring image{imagePath};
        const auto client = *owner;
        const auto require = [](bool value,const char* message) { if(!value) throw std::runtime_error(message); };
        const auto marker = [&](const wchar_t* suffix) { std::ofstream file(std::filesystem::path(image+suffix)); file << "observed"; };
        const auto waitFor = [&](const auto& predicate) {
            const auto deadline = GetTickCount64()+5000;
            while(!predicate() && GetTickCount64()<deadline) Sleep(5);
            require(predicate(),"Identity boundary condition timed out");
        };
        std::atomic<bool> available=false, releaseOutput=false, outputEntered=false;
        std::atomic<unsigned> presented=0;
        std::vector<TerminalConnection::ITerminalConnection> connections;
        // All captured storage predates release/Close/quiescence on every exit.
        const auto cleanup=wil::scope_exit([&] {
            releaseOutput=true;
            for(const auto& connection:connections) connection.Close();
            client->WaitForStopped();
        });
        const auto reject = [&](const auto& connection) {
            ConnectorConnectionIdentity value;
            value.Kind=ConnectorConnectionIdentityKind::Live; value.ProcessId=99;
            value.LaunchId.fill(1); value.ContextId.fill(2); value.SessionId.fill(3);
            value.Generation=7; value.InvalidationRevision=6;
            require(!TryGetConnectorConnectionIdentity(connection,value),"Boundary accepted ineligible adapter");
            require(value.Kind==ConnectorConnectionIdentityKind::None && value.ProcessId==0 && value.LaunchId==Uuid{} &&
                value.ContextId==Uuid{} && value.SessionId==Uuid{} && value.Generation==0 && value.InvalidationRevision==0,"Boundary retained stale query output");
        };
        const auto availabilityRejected = [&] {
            ConnectorAvailability value{true,3,99,88};
            require(!client->TryGetAvailability(value),"Unknown/stopped availability accepted");
            require(!value.Available && value.ReservedCount==0 && value.Generation==0 && value.InvalidationRevision==0,"Availability failure retained stale values");
        };
        const auto check = [&](const auto& connection,ConnectorConnectionIdentityKind kind,unsigned session) {
            ConnectorConnectionIdentity value;
            require(TryGetConnectorConnectionIdentity(connection,value),"Expected boundary identity refused");
            Uuid expected{}; expected[15]=static_cast<uint8_t>(session);
            require(value.Kind==kind && value.ProcessId==GetCurrentProcessId() && value.LaunchId==client->LaunchId() &&
                value.ContextId==client->ContextId() && value.InvalidationRevision==4 && value.Generation==(session?8:0) &&
                value.SessionId==expected,"Boundary identity fields mismatch");
        };
        const auto create = [&] { auto connection=CreateConnectorConnection(); connections.push_back(connection); connection.Start(); return connection; };
        BindConnectorClient(client);
        availabilityRejected();
        client->StartRouting([&](const auto& state) { available=state.Available; },[&] { ++presented; },[](uint32_t) {});
        marker(L".identity-routing");
        waitFor([&] { return available.load(); });
        ConnectorAvailability current;
        require(client->TryGetAvailability(current) && current.Available && current.ReservedCount==0 && current.Generation==8 && current.InvalidationRevision==4,"Known availability fields mismatch");
        auto refused=create();
        waitFor([&] { return std::filesystem::exists(image+L".identity-issued"); });
        require(refused.State()==TerminalConnection::ConnectionState::Connecting && refused.SessionId()==winrt::guid{},"Missing issued/unreserved Connecting prerequisite");
        reject(refused); marker(L".identity-unreserved");
        waitFor([&] { return refused.State()==TerminalConnection::ConnectionState::Failed; });
        require(refused.SessionId()==winrt::guid{},"Remote refusal reserved a session");
        check(refused,ConnectorConnectionIdentityKind::Ended,0);
        refused.Close(); reject(refused);
        auto reserved=create();
        waitFor([&] { return reserved.SessionId()!=winrt::guid{}; });
        require(reserved.State()==TerminalConnection::ConnectionState::Connecting,"Reserved-close prerequisite was Ready");
        check(reserved,ConnectorConnectionIdentityKind::Live,2);
        reserved.Close(); reject(reserved); marker(L".identity-reserved-closed");
        waitFor([&] { return std::filesystem::exists(image+L".identity-close-acked"); });
        auto pending=create();
        const auto token=pending.TerminalOutput([&](const winrt::hstring&) {
            outputEntered=true;
            const auto deadline=GetTickCount64()+7000;
            while(!releaseOutput && GetTickCount64()<deadline) Sleep(5);
            if(!releaseOutput) throw std::runtime_error("Identity output gate timed out");
        });
        waitFor([&] { return pending.State()==TerminalConnection::ConnectionState::Connected; });
        check(pending,ConnectorConnectionIdentityKind::Live,3);
        marker(L".identity-output-ready");
        waitFor([&] { return outputEntered.load(); });
        marker(L".identity-output-entered");
        waitFor([&] { return presented.load()==1; }); // Reader passed SessionEnded while consumer is blocked.
        require(pending.State()==TerminalConnection::ConnectionState::Connected && !releaseOutput,"Notice-pending prerequisite missing");
        reject(pending); marker(L".identity-notice-pending");
        releaseOutput=true;
        waitFor([&] { return pending.State()>=TerminalConnection::ConnectionState::Closed; });
        check(pending,ConnectorConnectionIdentityKind::Ended,0);
        pending.TerminalOutput(token); pending.Close(); reject(pending);
        auto live=create();
        waitFor([&] { return live.State()==TerminalConnection::ConnectionState::Connected; });
        check(live,ConnectorConnectionIdentityKind::Live,4);
        live.Close(); reject(live); marker(L".identity-connected-closed");
        waitFor([&] { return std::filesystem::exists(image+L".identity-connected-acked"); });
        auto stopped=create();
        waitFor([&] { return stopped.State()==TerminalConnection::ConnectionState::Connected; });
        check(stopped,ConnectorConnectionIdentityKind::Live,5);
        client->Stop(); reject(stopped); availabilityRejected();
        marker(L".done");
        return 0;
    }
    catch(const std::exception& error) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file << error.what(); return 85; }
    catch(...) { std::ofstream file(std::filesystem::path(std::wstring{imagePath}+L".error")); file << "Identity boundary native exception"; return 86; }
}
