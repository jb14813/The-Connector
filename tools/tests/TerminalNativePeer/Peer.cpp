#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "ConnectorPipeClient.h"
#include "../../native-terminal-app/overlay/WindowsTerminal/ConnectorDisplayIdentity.h"
#include "../../native-terminal-app/overlay/WindowsTerminal/ConnectorWindowMessage.h"
#ifndef CONNECTOR_PEER_DLL
#include "AllocationRefusal.h"
#endif
#include "EndpointScenarios.h"
#include "EndpointCloseScenario.h"
#include "EndpointStallScenario.h"
#include "EndpointCancelScenario.h"
#ifdef CONNECTOR_PEER_DLL
#include "AdapterScenario.h"
#endif
#include <bcrypt.h>
#include <fstream>
#include <filesystem>
#include <stdexcept>
#include <string>
#include <thread>
#include <iostream>

static int DisplayIdentityTests()
{
    using Connector::Bootstrap::ParseDisplayToken;
    using Connector::Bootstrap::ComposeCaption;
    const std::wstring first = L"Shell — first (192.0.2.1)";
    const std::wstring second = L"Shell — second (192.0.2.2)";
    if (ComposeCaption(first, false, L"remote") != first) return 24;
    if (ComposeCaption(first, true, L"") != first) return 25;
    if (ComposeCaption(first, true, L"renamed") != first + L" — renamed") return 26;
    if (ComposeCaption(first, true, L"Settings") != first + L" — Settings") return 27;
    if (ComposeCaption(second, true, L"renamed") != second + L" — renamed") return 28;
    if (ComposeCaption(first, false, L"renamed") != first) return 29;
    if (ParseDisplayToken(L"005300680065006C006C00202014002000610020002800620029") != L"Shell — a (b)") return 20;
    if (ParseDisplayToken(L"0022005CD83DDE00") != L"\"\\😀") return 21;
    if (ParseDisplayToken(std::wstring(620, L'4')).size() != 155) return 22;
    const std::wstring invalid[] = { L"", L"041", L"004G", L"00ff", L"D800", L"DC00", L"D8000041",
        L"0000", L"001F", L"007F", L"009F", L"061C", L"200B", L"200F", L"2028", L"202E", L"2060", L"2066", L"2069", L"FEFF", std::wstring(624, L'4') };
    for (const auto& token : invalid)
    {
        bool rejected = false;
        try { ParseDisplayToken(token); }
        catch (const std::invalid_argument&) { rejected = true; }
        if (!rejected) return 23;
    }
    std::cout << "PASS: native display parser, 3 valid + 21 malformed/bounded tokens; 6 actual caption-composition cases; no UI/authentication claim\n";
    return 0;
}

static int WindowMessageTests()
{
    const auto window = CreateWindowExW(0, L"STATIC", L"Connector fixture", 0, 0, 0, 0, 0,
        HWND_MESSAGE, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!window) return 30;
    const auto cleanup = [&] { DestroyWindow(window); };
    try
    {
        Connector::Bootstrap::WindowMessage slot{window, WM_APP + 91};
        for (int at = 0; at < 1000; ++at) slot.Post();
        MSG message{};
        size_t count = 0;
        while (PeekMessageW(&message, window, WM_APP + 91, WM_APP + 91, PM_REMOVE)) ++count;
        if (count != 1) { cleanup(); std::cout << "FAIL: queued notification count=" << count << "\n"; return 31; }
        slot.Consume();
        slot.Post();
        if (!PeekMessageW(&message, window, WM_APP + 91, WM_APP + 91, PM_REMOVE) ||
            PeekMessageW(&message, window, WM_APP + 91, WM_APP + 91, PM_REMOVE)) { cleanup(); return 32; }
        slot.Consume();
        cleanup();
        bool rejected = false;
        try { slot.Post(); } catch (const std::runtime_error&) { rejected = true; }
        if (!rejected) return 33;
        std::cout << "PASS: actual message-only HWND, 1000 notifications coalesced, rearm, destroyed-HWND refusal; no UI activation\n";
        return 0;
    }
    catch (...) { cleanup(); throw; }
}

#ifndef CONNECTOR_PEER_DLL
namespace Connector::Shell
{
    HANDLE LockAndVerifyParentImage(HANDLE parent)
    {
        std::wstring path(32768, L'\0'); DWORD size = static_cast<DWORD>(path.size());
        if (!QueryFullProcessImageNameW(parent, 0, path.data(), &size)) throw std::runtime_error("Fixture parent query failed");
        path.resize(size);
        if (std::filesystem::path(path).filename() != L"ConnectorLaunchHarness.exe") throw std::runtime_error("Fixture parent name mismatch");
        HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("Fixture parent lock failed");
        try
        {
            LARGE_INTEGER length{}; if (!GetFileSizeEx(file, &length) || length.QuadPart > 1024*1024) throw std::runtime_error("Fixture size invalid");
            std::vector<uint8_t> bytes(static_cast<size_t>(length.QuadPart)); DWORD read = 0;
            if (!ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) || read != bytes.size()) throw std::runtime_error("Fixture read failed");
            uint8_t digest[32]{};
            if (BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, bytes.data(), static_cast<ULONG>(bytes.size()), digest, 32) < 0) throw std::runtime_error("Fixture hash failed");
            constexpr char hex[] = "0123456789ABCDEF"; std::string actual;
            for (auto b : digest) { actual += hex[b >> 4]; actual += hex[b & 15]; }
            std::ifstream record(std::filesystem::path(path + L".sha256")); std::string expected; record >> expected;
            if (actual != expected) throw std::runtime_error("Fixture recorded parent hash mismatch");
            return file;
        }
        catch (...) { CloseHandle(file); throw; }
    }
}

#endif

int wmain(int argc, wchar_t** argv)
{
    try
    {
        if (argc == 2 && std::wstring_view(argv[1]) == L"--display-tests") return DisplayIdentityTests();
        if (argc == 2 && std::wstring_view(argv[1]) == L"--window-message-tests") return WindowMessageTests();
        std::wstring image(32768, L'\0'); image.resize(GetModuleFileNameW(nullptr, image.data(), static_cast<DWORD>(image.size())));
        const auto mode = std::filesystem::path(image).stem().wstring();
        const bool attacker = argc > 1 && std::wstring_view(argv[1]) == L"--attacker";
        const bool copied = argc > 1 && std::wstring_view(argv[1]) == L"--copied";
        { std::ofstream pids(std::filesystem::path(image + L".pids"), attacker || copied ? std::ios::app : std::ios::trunc); pids << GetCurrentProcessId() << '\n'; }
        if (argc != 6) return 2;
        if (Connector::Bootstrap::ParseDisplayToken(argv[5]) != L"Shell — fixture (127.0.0.1)") return 12;
        if (!attacker && !copied && std::wstring_view(argv[1]) != L"--connector") return 2;
        Connector::Shell::Uuid launch{}; size_t n = 0;
        std::wstring digits; for (wchar_t c : std::wstring(argv[3])) if (c != L'-') digits += c;
        if (digits.size() != 32) return 2;
        for (; n < 16; n++) launch[n] = static_cast<uint8_t>(std::stoul(digits.substr(n*2,2), nullptr, 16));
        auto parent = reinterpret_cast<HANDLE>(std::stoull(argv[4]));
        if (mode == L"extra-handle")
        {
            std::ifstream record(std::filesystem::path(image + L".extra-handle")); uint64_t extra = 0; record >> extra;
            if (!extra) return 10;
            SetEvent(reinterpret_cast<HANDLE>(extra)); // must not signal the deliberately inheritable parent event
        }
        if (mode == L"closed-parent") CloseHandle(parent);
        if (mode == L"wrong-server")
        {
            // Keep the genuine inherited parent handle but use a pipe served by
            // this fixture child. An implementation trusting argv alone would
            // finish this valid wire exchange and create the forbidden marker.
            std::wstring other = argv[2]; other.back() = other.back() == L'A' ? L'B' : L'A';
            auto path = L"\\\\.\\pipe\\" + other;
            HANDLE server = CreateNamedPipeW(path.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
                PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 8192, 8192, 0, nullptr);
            if (server == INVALID_HANDLE_VALUE) return 8;
            std::thread responder([=]
            {
                if (!ConnectNamedPipe(server, nullptr) && GetLastError() != ERROR_PIPE_CONNECTED) return;
                uint8_t hello[80]{}; DWORD count = 0;
                if (!ReadFile(server, hello, sizeof(hello), &count, nullptr) || count != sizeof(hello)) return;
                auto welcome = Connector::Shell::EncodeFrame({Connector::Shell::FrameKind::ServerWelcome,16,launch,{},0,0,0,0},
                    std::array<uint8_t,16>{1});
                WriteFile(server, welcome.data(), static_cast<DWORD>(welcome.size()), &count, nullptr);
            });
            bool accepted = false;
            try { auto client = Connector::Shell::ConnectorPipeClient::Connect(other, launch, parent); accepted = true; }
            catch (...) { }
            responder.join(); CloseHandle(server);
            if (accepted) { std::ofstream marker(std::filesystem::path(image + L".native-authorized")); marker << "wrong-server"; }
            return accepted ? 9 : 0;
        }
        if (!attacker && !copied && (mode == L"wrong-peer" || mode == L"copied-arguments"))
        {
            auto command = L"\"" + image + L"\" " + (mode == L"wrong-peer" ? L"--attacker " : L"--copied ") + argv[2] + L" " + argv[3] + L" " + argv[4] + L" " + argv[5];
            STARTUPINFOW si{}; si.cb = sizeof(si); PROCESS_INFORMATION pi{};
            if (!CreateProcessW(image.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) return 4;
            CloseHandle(pi.hThread); CloseHandle(pi.hProcess); Sleep(20000); return 5;
        }
        if (mode == L"no-connect") { Sleep(20000); return 5; }
        if (attacker || mode == L"wrong-launch" || mode == L"malformed" || mode == L"early-open" || mode == L"delayed-hello" || mode == L"handshake-exit" || mode == L"partial")
        {
            const auto path = std::wstring(L"\\\\.\\pipe\\") + argv[2];
            HANDLE pipe = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
            if (pipe == INVALID_HANDLE_VALUE) return 6;
            if (mode == L"handshake-exit") { CloseHandle(pipe); return 0; }
            if (mode == L"delayed-hello") Sleep(7000);
            auto wrong = launch; if (mode == L"wrong-launch") wrong[0] ^= 0xff;
            std::vector<uint8_t> bytes;
            if (mode == L"early-open") bytes = Connector::Shell::EncodeFrame({Connector::Shell::FrameKind::OpenRequest,8,launch,{},0,0,1,0}, std::array<uint8_t,8>{80,0,0,0,24,0,0,0});
            else bytes = Connector::Shell::EncodeFrame({Connector::Shell::FrameKind::ClientHello,0,wrong,{},0,0,0,0}, {});
            if (mode == L"malformed") bytes[0] = 0;
            DWORD written = 0; WriteFile(pipe, bytes.data(), mode == L"partial" ? 1 : static_cast<DWORD>(bytes.size()), &written, nullptr);
            if (mode == L"partial") Sleep(7000);
            uint8_t response[96]{}; DWORD read = 0;
            // Attack fixture never dispatches SSH; its write is a protocol attempt only.
            ReadFile(pipe, response, sizeof(response), &read, nullptr);
            if (attacker && read == sizeof(response))
            {
                auto request = Connector::Shell::EncodeFrame({Connector::Shell::FrameKind::OpenRequest,8,launch,{},0,0,1,0},
                    std::array<uint8_t,8>{80,0,0,0,24,0,0,0});
                WriteFile(pipe, request.data(), static_cast<DWORD>(request.size()), &written, nullptr);
            }
            CloseHandle(pipe); return 0;
        }
        auto client = Connector::Shell::ConnectorPipeClient::Connect(argv[2], launch, parent);
        if (mode.starts_with(L"native-cleanup-"))
        {
            bool expected = false;
            try
            {
                const auto result = mode.starts_with(L"native-cleanup-close-") ?
                    RunEndpointCloseScenario(client,image) : RunEndpointScenario(client,image);
                expected = (mode == L"native-cleanup-return" && result == 30) ||
                    (mode == L"native-cleanup-close-return" && result == 53);
            }
            catch (const std::runtime_error& error)
            {
                expected = mode.ends_with(L"-throw") && std::string_view(error.what()) == "Expected fixture cleanup unwind.";
            }
            // No caller-side stop can mask a missing scenario scope barrier.
            const bool drained = expected && client->IsStopped();
            { std::ofstream result(std::filesystem::path(image+L".cleanup-result")); result << (drained ? "expected-exit-stopped" : "incomplete"); }
            return drained ? 0 : 94;
        }
        if (mode == L"native-stalls") return RunEndpointStallScenario(client, image);
        if (mode == L"native-cancel-late") return RunEndpointCancelScenario(client, image);
#ifdef CONNECTOR_PEER_DLL
        if (mode.starts_with(L"factory-") || mode == L"native-factory-race") return RunFactoryScenario(std::move(client), image);
        if (mode.starts_with(L"host-adapter")) return RunAdapterScenario(client, image);
#endif
        if (mode == L"host-endpoint-close") return RunEndpointCloseScenario(client, image);
        if (mode.starts_with(L"host-endpoint")) return RunEndpointScenario(client, image);
        if (mode.starts_with(L"host-"))
        {
            bool requested = false;
            for (;;)
            {
                const auto frame = client->Read();
                if (frame.Header.Kind == Connector::Shell::FrameKind::Availability && !requested)
                {
                    requested = true;
                    client->Write({Connector::Shell::FrameKind::OpenRequest,8,launch,{},frame.Header.Generation,frame.Header.InvalidationRevision,1,0},
                        std::array<uint8_t,8>{80,0,0,0,24,0,0,0});
                }
                if (frame.Header.Kind == Connector::Shell::FrameKind::SessionReady)
                {
                    { std::ofstream marker(std::filesystem::path(image + L".ready")); marker << GetCurrentProcessId(); }
                    if (mode == L"host-blocked-writer") { Sleep(20000); return 5; }
                    if (mode == L"host-relaunch" && !std::filesystem::exists(image + L".once"))
                    {
                        std::ofstream marker(std::filesystem::path(image + L".once")); marker << "first exit";
                        return 0;
                    }
                }
                if (frame.Header.Kind == Connector::Shell::FrameKind::CloseCompanion)
                {
                    std::ofstream marker(std::filesystem::path(image + L".reason"), std::ios::app);
                    marker << static_cast<unsigned>(frame.Payload[0]) << '\n';
                    return 0;
                }
            }
        }
        if (mode == L"closed-parent") { std::ofstream marker(std::filesystem::path(image + L".native-authorized")); marker << "closed-parent"; }
        client->Write({Connector::Shell::FrameKind::OpenRequest,8,launch,{},0,0,1,0}, std::array<uint8_t,8>{80,0,0,0,24,0,0,0});
        if (mode == L"write-stall") { Sleep(20000); return 5; }
        if (mode == L"native-partial" || mode == L"native-wrong-direction")
        {
            try { client->Read(); return 11; }
            catch (...) { std::ofstream marker(std::filesystem::path(image + L".read-rejected")); marker << "rejected"; return 0; }
        }
        const auto close = client->Read();
        if (mode == L"ignore-close") Sleep(20000);
        return close.Header.Kind == Connector::Shell::FrameKind::CloseCompanion ? 0 : 3;
    }
    catch (...) { return 1; }
}
