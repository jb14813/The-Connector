#pragma once
#include "ConnectorPipeClient.h"
#include <atomic>
#include <condition_variable>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <thread>

// Test-owned typed protocol peer on the other side isolates native timers from
// the broker's independent timers. No synthetic clock or shipped test switch.
inline int RunEndpointStallScenario(const std::shared_ptr<Connector::Shell::ConnectorPipeClient>& client, const std::wstring& image)
{
    using namespace Connector::Shell;
    std::mutex gate;
    std::condition_variable changed;
    bool available = false, stopped = false, release = false;
    unsigned ready = 0, ended = 0, inputDirectionOutput = 0;
    bool wrongEnd = false;
    std::shared_ptr<ConnectorPipeSession> inputStall, outputStall, idle;
    struct Drain
    {
        std::shared_ptr<ConnectorPipeClient> Client;
        std::mutex& Gate; std::condition_variable& Changed; bool& Release;
        ~Drain() { { std::lock_guard lock{Gate}; Release = true; Changed.notify_all(); } Client->WaitForStopped(); }
    } drain{client, gate, changed, release};
    client->StartRouting([&](const auto& state) { std::lock_guard lock{gate}; available = state.Available; changed.notify_all(); }, [] {},
        [&](uint32_t) { std::lock_guard lock{gate}; stopped = true; changed.notify_all(); });
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return available || stopped; }) || stopped) return 80;
    }
    const auto state = [&](const ConnectorSessionNotice& notice) {
        std::lock_guard lock{gate};
        if (notice.State == ConnectorSessionState::Ready) ++ready;
        if (notice.State == ConnectorSessionState::Ended) { ++ended; wrongEnd |= notice.Reason != 10 || !notice.DiscardOutput; }
        changed.notify_all();
    };
    inputStall = client->RequestOpen(80, 24, {state, [&](std::u16string_view text) {
        if (text != u"p") throw std::runtime_error("Invalid opposite-direction progress.");
        std::lock_guard lock{gate}; ++inputDirectionOutput;
    }});
    outputStall = client->RequestOpen(80, 24, {state, [&](std::u16string_view text) {
        if (text != u"blocked") throw std::runtime_error("Invalid stalled output.");
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{40}, [&] { return release; })) throw std::runtime_error("Fixture release timed out.");
    }});
    idle = client->RequestOpen(80, 24, {state, [](std::u16string_view) { throw std::runtime_error("Idle session received output."); }});
    if (!inputStall || !outputStall || !idle) return 81;
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return ready == 3 || stopped; }) || stopped) return 82;
    }
    if (!inputStall->QueueInput(u"held")) return 83;
    const auto began = GetTickCount64();
    while (GetTickCount64()-began < 32000)
    {
        // Continued input and InputAccepted for this output-stalled session
        // must not reset its independent output-consumption clock.
        (void)outputStall->QueueInput(u"p");
        std::unique_lock lock{gate};
        if (changed.wait_for(lock, std::chrono::milliseconds{400}, [&] { return stopped; })) return 84;
    }
    { std::lock_guard lock{gate}; release = true; changed.notify_all(); }
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{3}, [&] { return ended == 2 || stopped; }) || stopped || wrongEnd || inputDirectionOutput < 20) return 85;
    }
    if (inputStall->QueueInput(u"forbidden") || outputStall->QueueInput(u"forbidden") || !idle->QueueInput(u"idle-alive")) return 86;
    { std::ofstream marker(std::filesystem::path(image+L".stall-result")); marker << "two-native-stalls;idle-alive;opposite-progress=" << inputDirectionOutput; }
    std::unique_lock lock{gate};
    if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return stopped; })) return 87;
    return 0;
}
