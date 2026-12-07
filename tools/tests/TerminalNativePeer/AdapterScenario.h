#pragma once
#include "ConnectorPipeClient.h"
#include <filesystem>
#include <fstream>
#include <condition_variable>
#include <thread>

inline int RunFactoryScenario(std::shared_ptr<Connector::Shell::ConnectorPipeClient> client, const std::wstring& image)
{
    std::atomic<bool> available = false;
    struct Drain { std::shared_ptr<Connector::Shell::ConnectorPipeClient>& Client; ~Drain() { if (Client) Client->WaitForStopped(); } } drain{client};
    const auto mode = std::filesystem::path(image).stem();
    const bool race = mode == L"native-factory-race";
    if (race || mode == L"factory-stopped-start")
    {
        client->StartRouting([&](const auto& state) { available = state.Available; }, [] {}, [](uint32_t) {});
        const auto deadline = GetTickCount64()+5000;
        while (!available && !client->IsStopped() && GetTickCount64()<deadline) Sleep(5);
        if (!available || client->IsStopped()) return 76;
    }
    const auto path = std::filesystem::path(image).parent_path()/L"Control.Unit.Tests.dll";
    const auto module = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!module) return 73;
    const auto run = reinterpret_cast<int(*)(std::shared_ptr<Connector::Shell::ConnectorPipeClient>*, uint32_t) noexcept>(GetProcAddress(module, "RunConnectorFactoryFixture"));
    if (!run) return 74;
    const std::wstring modes[]{L"factory-unbound",L"factory-null",L"factory-rebind",L"factory-stopped-create",L"factory-stopped-start",L"factory-expired",L"native-factory-race"};
    for (uint32_t scenario = 0; scenario < std::size(modes); ++scenario)
    {
        if (mode == modes[scenario])
        {
            const auto result = run(&client, scenario);
            std::ofstream file(std::filesystem::path(image+(race ? L".race-result" : L".factory-result"))); file << result;
            return result;
        }
    }
    return 75;
}

inline int RunAdapterScenario(const std::shared_ptr<Connector::Shell::ConnectorPipeClient>& client, const std::wstring& image)
{
    if (std::filesystem::path(image).stem().wstring().starts_with(L"host-adapter-identity") ||
        std::filesystem::path(image).stem().wstring().starts_with(L"host-adapter-capacity"))
    {
        const auto path = std::filesystem::path(image).parent_path()/L"Control.Unit.Tests.dll";
        const auto module = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!module) return 83;
        const auto entry = std::filesystem::path(image).stem() == L"host-adapter-capacity-late-refusal" ? "RunConnectorLateCapacityRefusalFixture" :
            std::filesystem::path(image).stem() == L"host-adapter-capacity-refusal" ? "RunConnectorCapacityRefusalFixture" :
            std::filesystem::path(image).stem().wstring().starts_with(L"host-adapter-capacity") ? "RunConnectorCapacityFixture" :
            std::filesystem::path(image).stem() == L"host-adapter-identity-boundaries" ? "RunConnectorIdentityBoundaryFixture" : "RunConnectorIdentityFixture";
        const auto run = reinterpret_cast<int(*)(const std::shared_ptr<Connector::Shell::ConnectorPipeClient>*, const wchar_t*) noexcept>(GetProcAddress(module,entry));
        if (!run) return 84;
        return run(&client,image.c_str()); // test module retained through process exit
    }
    std::mutex gate;
    std::condition_variable changed;
    bool available = false, stopped = false;
    struct Drain { std::shared_ptr<Connector::Shell::ConnectorPipeClient> Client; ~Drain() { Client->WaitForStopped(); } } drain{client};
    client->StartRouting([&](const auto& state) { std::lock_guard lock{gate}; available = state.Available; changed.notify_all(); }, [] {},
        [&](uint32_t reason) {
            { std::ofstream file(std::filesystem::path(image+L".reason")); file << reason; }
            std::lock_guard lock{gate}; stopped = true; changed.notify_all();
        });
    {
        std::unique_lock lock{gate};
        if (!changed.wait_for(lock, std::chrono::seconds{5}, [&] { return available || stopped; }) || stopped) return 61;
    }
    // EXE-side bind and test-DLL-side create must share this imported DLL state.
    try { Connector::Shell::BindConnectorClient(client); }
    catch (...) { std::ofstream file(std::filesystem::path(image+L".phase")); file << "authenticated-bind-failed"; throw; }
    std::wstring loaded(32768, L'\0');
    loaded.resize(GetModuleFileNameW(GetModuleHandleW(L"TerminalConnection.dll"), loaded.data(), static_cast<DWORD>(loaded.size())));
    if (!std::filesystem::equivalent(loaded, std::filesystem::path(image).parent_path()/L"TerminalConnection.dll")) return 62;
    { std::ofstream file(std::filesystem::path(image+L".peer-module")); file << std::filesystem::path(loaded); }
    const auto path = std::filesystem::path(image).parent_path()/L"Control.Unit.Tests.dll";
    const auto module = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!module) return 63;
    // Keep the test DLL loaded until process exit; no callback/deleter can enter
    // unloaded code, including failure paths. This is not shipped loader code.
    const auto run = reinterpret_cast<int(*)(const wchar_t*) noexcept>(GetProcAddress(module, "RunConnectorAdapterFixture"));
    if (!run) return 64;
    std::jthread stopWorker;
    if (std::filesystem::path(image).stem() == L"host-adapter-shared-stop")
    {
        stopWorker = std::jthread([&, client](std::stop_token cancel) {
            while (!cancel.stop_requested() && !std::filesystem::exists(image+L".stop")) Sleep(5);
            if (cancel.stop_requested()) return;
            client->Stop();
            { std::ofstream file(std::filesystem::path(image+L".stop-entered")); file << "stopped"; }
            client->WaitForStopped();
            // Observe at the actual return boundary, not an earlier host-side
            // negative snapshot that scheduling can make vacuous.
            const bool callbackExited = std::filesystem::exists(image+L".callback-exited");
            const bool released = std::filesystem::exists(image+L".release");
            { std::ofstream file(std::filesystem::path(image+L".stop-quiesced")); file << (callbackExited && released ? "joined-after-callback" : "returned-before-callback"); }
        });
    }
    const auto result = run(image.c_str());
    if (result) return result;
    std::unique_lock lock{gate};
    if (!changed.wait_for(lock, std::chrono::seconds{10}, [&] { return stopped; })) return 65;
    return 0;
}
