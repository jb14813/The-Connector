#pragma once
#include "ConnectorPipeClient.h"
#include <atomic>
#include <condition_variable>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <thread>

inline int RunEndpointCloseScenario(const std::shared_ptr<Connector::Shell::ConnectorPipeClient>& client, const std::wstring& image)
{
    using namespace Connector::Shell;
    std::mutex gate;
    std::condition_variable changed;
    bool available = false, stopped = false, release = false, blocked = false, other = false, callbackReturned = false;
    unsigned ready = 0, outputCalls = 0;
    std::atomic<bool> closeReturned = false;
    const auto marker = [&](const wchar_t* suffix, const char* value) { std::ofstream output(std::filesystem::path(image + suffix)); output << value; };
    const auto waitFile = [&](const wchar_t* suffix) {
        const auto until = GetTickCount64()+5000;
        while (!std::filesystem::exists(image+suffix) && GetTickCount64()<until) Sleep(5);
        return std::filesystem::exists(image+suffix);
    };
    const auto mode = std::filesystem::path(image).stem();
    const bool cleanupReturn = mode == L"native-cleanup-close-return";
    const bool cleanupThrow = mode == L"native-cleanup-close-throw";
    std::shared_ptr<ConnectorPipeSession> first, second;
    std::thread closer;
    // Release first, then drain routing and the explicit closer. All captures
    // and session owners above remain alive through both joins on every exit.
    struct Drain { std::function<void()> Action; ~Drain() { Action(); } } drain{[&] {
        { std::lock_guard lock{gate}; release = true; changed.notify_all(); }
        client->WaitForStopped();
        if (closer.joinable()) closer.join();
        if (cleanupReturn || cleanupThrow)
            marker(L".scope-drained", stopped && blocked && callbackReturned &&
                (!cleanupThrow || closeReturned) ? "released-callback-routing-closer-drained" : "incomplete");
    }};
    client->StartRouting([&](const ConnectorAvailability& state) { std::lock_guard lock{gate}; available = state.Available; changed.notify_all(); }, [] {},
        [&](uint32_t reason) {
            { std::ofstream output(std::filesystem::path(image+L".reason"), std::ios::app); output << reason << '\n'; }
            std::lock_guard lock{gate}; stopped = true; changed.notify_all();
        });
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return available || stopped; }) || stopped) return 40;
    }
    const auto onState = [&](const ConnectorSessionNotice& notice) {
        std::lock_guard lock{gate}; if (notice.State == ConnectorSessionState::Ready) ++ready; changed.notify_all();
    };
    first = client->RequestOpen(80, 24, {onState, [&](std::u16string_view text) {
        std::unique_lock lock{gate}; ++outputCalls; blocked = true; changed.notify_all();
        if (cleanupReturn || cleanupThrow) marker(L".blocked", "callback-entered");
        if (text.size() != 4096 || !changed.wait_for(lock, std::chrono::seconds{10}, [&] { return release; }))
            throw std::runtime_error("Fixture delivery gate failed.");
        callbackReturned = true;
    }});
    second = client->RequestOpen(80, 24, {onState, [&](std::u16string_view text) {
        if (text != u"other") throw std::runtime_error("Fixture second output mismatch.");
        std::lock_guard lock{gate}; other = true; changed.notify_all(); marker(L".other", "parsed");
    }});
    if (!first || !second) return 41;
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return ready == 2 || stopped; }) || stopped) return 42;
    }
    { std::ofstream output(std::filesystem::path(image+L".ready")); output << GetCurrentProcessId(); }
    if (!waitFile(L".canclose")) { std::lock_guard lock{gate}; release = true; changed.notify_all(); return 43; }
    if (cleanupReturn)
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return blocked; })) return 54;
        return 53;
    }
    closer = std::thread([&] { first->Close(); closeReturned = true; marker(L".closed", "returned"); });
    if (cleanupThrow)
    {
        if (!waitFile(L".failure")) throw std::runtime_error("Missing fixture failure coordination.");
        throw std::runtime_error("Expected fixture cleanup unwind.");
    }
    const bool closeReachedBroker = waitFile(L".release");
    const bool returnedEarly = closeReturned.load();
    { std::lock_guard lock{gate}; release = true; changed.notify_all(); }
    closer.join();
    if (!closeReachedBroker || returnedEarly || !closeReturned || !blocked || !other || outputCalls != 1) return 44;
    if (first->QueueInput(u"forbidden") || !second->QueueInput(u"still-live")) return 45;
    marker(L".done", "quiesced");
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return stopped; })) return 46;
    }
    second->Close(); client->Stop();
    return 0;
}
