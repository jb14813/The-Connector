#pragma once
#include "ConnectorPipeClient.h"
#include <atomic>
#include <condition_variable>
#include <filesystem>
#include <fstream>
#include <mutex>

// Real authenticated client, test-owned consumers. Actual ControlCore is a
// separate fixture; these callbacks must not be described as renderer proof.
inline int RunEndpointScenario(const std::shared_ptr<Connector::Shell::ConnectorPipeClient>& client, const std::wstring& image)
{
    using namespace Connector::Shell;
    std::mutex gate;
    std::condition_variable changed;
    bool available = false, stopped = false, ready = false;
    const bool stream = std::filesystem::path(image).stem() == L"host-endpoint-stream";
    const bool invalidate = std::filesystem::path(image).stem() == L"host-endpoint-invalidate";
    const bool eof = std::filesystem::path(image).stem() == L"host-endpoint-eof";
    const bool readError = std::filesystem::path(image).stem() == L"host-endpoint-read-error";
    const bool inputLimit = std::filesystem::path(image).stem() == L"host-endpoint-input-limit";
    const auto phase = [&](const char* value) { std::ofstream marker(std::filesystem::path(image + L".phase"), std::ios::app); marker << value << '\n'; };
    bool ended = false;
    std::u16string output;
    std::shared_ptr<ConnectorPipeSession> session, replacement;
    // Declared after every callback capture/session owner, before routing starts.
    struct Drain
    {
        std::shared_ptr<ConnectorPipeClient> Client;
        const std::wstring& Image;
        const bool& Stopped;
        ~Drain()
        {
            Client->WaitForStopped();
            if (std::filesystem::path(Image).stem().wstring().starts_with(L"native-cleanup-"))
            {
                std::ofstream marker(std::filesystem::path(Image+L".scope-drained"));
                marker << (Stopped ? "routing-drained" : "incomplete");
            }
        }
    } drain{client,image,stopped};
    client->StartRouting([&](const ConnectorAvailability& state) {
        if (invalidate) phase(state.Available ? "available" : "unavailable");
        std::lock_guard lock{gate}; available = state.Available; changed.notify_all();
    }, [] {}, [&](uint32_t reason) {
        { std::ofstream marker(std::filesystem::path(image + L".reason"), std::ios::app); marker << reason << '\n'; }
        std::lock_guard lock{gate}; stopped = true; changed.notify_all();
    });
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return available || stopped; }) || stopped) return 30;
    }
    if (std::filesystem::path(image).stem() == L"native-cleanup-throw")
        throw std::runtime_error("Expected fixture cleanup unwind.");
#ifndef CONNECTOR_PEER_DLL
    const auto mode = std::filesystem::path(image).stem().wstring();
    if (mode.starts_with(L"host-endpoint-open-allocation-"))
    {
        const auto ordinal = static_cast<int>(mode.back() - L'0');
        if (ordinal < 0 || ordinal > 6) return 50;
        // Construct callbacks before arming: only allocations made by the real
        // RequestOpen are refused. The following normal open is the sentinel.
        ConnectorSessionCallbacks callbacks{[](const ConnectorSessionNotice&) {}, [](std::u16string_view) {}};
        bool rejected = false;
        FixtureAllocation::Arm(ordinal);
        try
        {
            auto unexpected = client->RequestOpen(70, 20, std::move(callbacks));
            FixtureAllocation::Disarm();
            if (unexpected) unexpected->Close();
        }
        catch (const std::bad_alloc&) { FixtureAllocation::Disarm(); rejected = true; }
        catch (...) { FixtureAllocation::Disarm(); throw; }
        {
            std::ofstream marker(std::filesystem::path(image + L".allocations"));
            marker << "ordinal=" << ordinal << ", rejected=" << rejected << ", sizes=";
            for (size_t at = 0; at < FixtureAllocation::Count; ++at) marker << FixtureAllocation::Sizes[at] << ',';
        }
        if (!rejected || !FixtureAllocation::Refused) return 51;
        phase("request-allocation-refused");
        { std::ofstream marker(std::filesystem::path(image + L".allocation")); marker << ordinal; }
    }
#endif
    session = client->RequestOpen(80, 24, {
        [&](const ConnectorSessionNotice& notice) {
            std::lock_guard lock{gate}; ready = notice.State == ConnectorSessionState::Ready;
            ended = notice.State == ConnectorSessionState::Ended;
            if (ended && (eof || readError || inputLimit))
            {
                const auto expectedReason = inputLimit ? 8 : readError ? 3 : 1;
                if (notice.Reason != expectedReason || notice.DiscardOutput != inputLimit ||
                    (!inputLimit && output.size() != 40003)) throw std::runtime_error("Fixture final drain/end mismatch.");
                std::ofstream marker(std::filesystem::path(image + L".ended")); marker << "exact";
            }
            changed.notify_all();
        }, [&](std::u16string_view text) {
            output.append(text);
            if (output.size() == 40003)
            {
                const auto expected = std::u16string(40000, u'x') + std::u16string{u'\0', 0xd83d, 0xde00};
                if (output != expected) throw std::runtime_error("Fixture output mismatch.");
                std::ofstream marker(std::filesystem::path(image + L".output")); marker << "exact";
            }
        } });
    if (!session) return 31;
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return ready || stopped; }) || stopped) return 32;
    }
    { std::ofstream marker(std::filesystem::path(image + L".ready")); marker << GetCurrentProcessId(); }
    if (stream)
    {
        const auto input = std::u16string(4095, u'i') + std::u16string{0xd83d, 0xde00, u'\0'};
        if (!session->QueueInput(input)) return 34;
        session->Resize(101, 31);
    }
    if (inputLimit && session->QueueInput(std::u16string(65537, u'i'))) return 47;
    if (eof || readError || inputLimit)
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return ended || stopped; }) || stopped) return 48;
        lock.unlock();
        if (session->QueueInput(u"no-replay")) return 49;
        std::ofstream marker(std::filesystem::path(image + L".done")); marker << "ended-input-rejected";
    }
    if (invalidate)
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return (!available && ended) || stopped; }) || stopped) return 35;
        lock.unlock();
        if (session->QueueInput(u"must-not-replay")) return 36;
        { std::ofstream marker(std::filesystem::path(image + L".invalidated")); marker << "ended"; }
        lock.lock();
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return available || stopped; }) || stopped) return 37;
        ready = false;
        lock.unlock();
        phase("requesting-fresh");
        replacement = client->RequestOpen(90, 30, {
            [&](const ConnectorSessionNotice& notice) { std::lock_guard stateLock{gate}; ready = notice.State == ConnectorSessionState::Ready; changed.notify_all(); },
            [](std::u16string_view) {} });
        if (!replacement) return 38;
        phase("fresh-request-returned");
        lock.lock();
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return ready || stopped; }) || stopped) return 39;
        { std::ofstream marker(std::filesystem::path(image + L".reopened")); marker << "fresh"; }
    }
    std::unique_lock lock{gate};
    if (!changed.wait_for(lock, std::chrono::seconds{10}, [&] { return stopped; })) return 33;
    lock.unlock();
    session->Close();
    if (replacement) replacement->Close();
    client->Stop();
    return 0;
}
