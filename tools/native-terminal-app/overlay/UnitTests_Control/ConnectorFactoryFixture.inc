// Fresh-process, test-DLL-only factory cases. Never part of runtime inventory.
extern "C" __declspec(dllexport) int RunConnectorFactoryFixture(std::shared_ptr<::Connector::Shell::ConnectorPipeClient>* owner, uint32_t scenario) noexcept
{
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        const auto apartment = wil::scope_exit([] { winrt::uninit_apartment(); });
        const auto require = [](bool value) { if (!value) throw std::runtime_error("Factory fixture condition failed."); };
        const auto rejects = [&](const auto& operation) {
            try { operation(); } catch (const winrt::hresult_illegal_method_call&) { return; }
            throw std::runtime_error("Factory did not reject revoked authority.");
        };
        require(owner && *owner);
        using namespace ::Connector::Shell;
        if (scenario == 0) { rejects([] { CreateConnectorConnection(); }); return 0; }
        if (scenario == 1) rejects([] { BindConnectorClient({}); });
        BindConnectorClient(*owner);
        if (scenario == 1) { require(!CreateConnectorConnection()); return 0; } // bound but no Availability
        if (scenario == 2) { rejects([&] { BindConnectorClient(*owner); }); return 0; }
        if (scenario == 3)
        {
            (*owner)->WaitForStopped(); rejects([] { CreateConnectorConnection(); }); return 0;
        }
        if (scenario == 4)
        {
            auto connection = CreateConnectorConnection();
            require(connection!=nullptr); // authentic available pre-Start prerequisite
            (*owner)->WaitForStopped();
            connection.Start(); connection.Start();
            require(connection.State() == TerminalConnection::ConnectionState::Failed && connection.SessionId() == winrt::guid{});
            connection.WriteInput(winrt::array_view<const char16_t>{u"forbidden", 9});
            connection.Close(); return 0;
        }
        if (scenario == 5)
        {
            const std::weak_ptr<ConnectorPipeClient> expired = *owner;
            (*owner)->WaitForStopped(); owner->reset(); require(expired.expired());
            rejects([] { CreateConnectorConnection(); }); return 0;
        }
        if (scenario == 6)
        {
            auto existing = CreateConnectorConnection();
            TerminalConnection::ITerminalConnection created{nullptr};
            std::shared_ptr<ConnectorPipeSession> requested;
            std::atomic<unsigned> arrived = 0, unexpected = 0;
            std::atomic<bool> go = false;
            std::vector<std::jthread> workers;
            for (unsigned operation = 0; operation < 4; ++operation)
            {
                workers.emplace_back([&, operation](std::stop_token cancel) {
                    try
                    {
                        winrt::init_apartment(winrt::apartment_type::multi_threaded);
                        const auto apartment = wil::scope_exit([] { winrt::uninit_apartment(); });
                        ++arrived;
                        while (!go && !cancel.stop_requested()) Sleep(0);
                        if (cancel.stop_requested()) return;
                        if (operation == 0)
                        {
                            try { created = CreateConnectorConnection(); if (created) created.Start(); }
                            catch (const winrt::hresult_illegal_method_call&) { }
                        }
                        else if (operation == 1) existing.Start();
                        else if (operation == 2) requested = (*owner)->RequestOpen(80,24,{});
                        else (*owner)->Stop();
                    }
                    catch (...) { ++unexpected; }
                });
            }
            const auto deadline = GetTickCount64()+5000;
            while (arrived != 4 && GetTickCount64()<deadline) Sleep(1);
            go = true;
            for (auto& worker : workers) worker.join();
            (*owner)->WaitForStopped();
            require(arrived == 4 && unexpected == 0 && (*owner)->IsStopped());
            rejects([] { CreateConnectorConnection(); });
            require(!(*owner)->RequestOpen(80,24,{}));
            existing.Start(); existing.WriteInput(winrt::array_view<const char16_t>{u"forbidden",9}); existing.Close();
            require(existing.State() == TerminalConnection::ConnectionState::Closed || existing.State() == TerminalConnection::ConnectionState::Failed);
            if (created) { created.Start(); created.WriteInput(winrt::array_view<const char16_t>{u"forbidden",9}); created.Close(); }
            if (requested) { require(!requested->QueueInput(u"forbidden")); requested->Close(); }
            return 0;
        }
        return 71;
    }
    catch (...) { return 70; }
}
