#pragma once
#include "ConnectorPipeClient.h"
#include <atomic>
#include <filesystem>
#include <fstream>
#include <thread>

inline int RunEndpointCancelScenario(const std::shared_ptr<Connector::Shell::ConnectorPipeClient>& client, const std::wstring& image)
{
    using namespace Connector::Shell;
    std::atomic<bool> available = false, presented = false, stopped = false;
    std::atomic<unsigned> ready = 0, output = 0;
    std::shared_ptr<ConnectorPipeSession> first, second;
    struct Drain { std::shared_ptr<ConnectorPipeClient> Client; ~Drain() { Client->WaitForStopped(); } } drain{client};
    const auto wait = [&](const auto& predicate) {
        const auto deadline = GetTickCount64()+5000;
        while (!predicate() && !stopped && GetTickCount64()<deadline) Sleep(5);
        if (!predicate()) throw std::runtime_error("Native cancel fixture deadline.");
    };
    client->StartRouting([&](const auto& state) { available = state.Available; }, [&] { presented = true; }, [&](uint32_t) { stopped = true; });
    wait([&] { return available.load(); });
    const ConnectorSessionCallbacks callbacks{[&](const auto& notice) { if (notice.State == ConnectorSessionState::Ready) ++ready; }, [&](std::u16string_view) { ++output; }};
    first = client->RequestOpen(80, 24, callbacks);
    if (!first) return 90;
    wait([&] { return std::filesystem::exists(image+L".cancel"); });
    first->Close(); first->Close();
    wait([&] { return presented.load(); }); // Ordered behind late Result/Ready/Output.
    if (ready != 0 || output != 0 || first->QueueInput(u"forbidden")) return 91;
    second = client->RequestOpen(90, 30, callbacks);
    if (!second) return 92;
    wait([&] { return ready == 1; });
    if (!second->QueueInput(u"fresh")) return 93;
    { std::ofstream file(std::filesystem::path(image+L".cancel-result")); file << "late-result-ready-output-inert;fresh-request-live"; }
    wait([&] { return stopped.load(); });
    return 0;
}
